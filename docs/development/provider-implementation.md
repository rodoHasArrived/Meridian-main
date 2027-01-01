# Data Provider Implementation Guide

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28

## Overview

Implement a provider against the contract its caller actually consumes, then wire the corresponding
factory and host path. A class, metadata flag, attribute, or DI registration alone is not runtime
activation. The [capability matrix](../reference/provider-capability-matrix.md) separates shared
contract coverage, implementation maturity, configured availability, and live-provider acceptance.

This guide replaces the former `Adapters/Streaming`, `Adapters/Backfill`, `Adapters/Historical`,
and `Adapters/SymbolSearch` recipes. Concrete implementations live in direct provider-family
folders under `src/Meridian.Infrastructure/Adapters/`; shared adapter machinery lives in `Core/`.

A REST/JSON daily-bar source that needs no custom logic can be added without C# as a
[declarative connector](declarative-connectors.md). Write an adapter when the provider needs
streaming, non-daily data, custom authentication or behavior a definition cannot express.

## Provider SDK (`Meridian.ProviderSdk`)

The runtime inventory is declared by
[`ProviderCapabilityDescriptorCatalog`](../../src/Meridian.Infrastructure/Adapters/Core/ProviderCapabilityDescriptorCatalog.cs):

| Capability slot | Contract |
| --- | --- |
| Streaming | `IMarketDataClient` |
| Historical | `IHistoricalDataProvider` |
| Search | `ISymbolSearchProvider` |
| Options | `IOptionsChainProvider` |
| Corporate actions | `ICorporateActionProvider` |
| Brokerage | `IBrokerageGateway` |

**Account capabilities.** The
[account catalog](../../src/Meridian.Application/ProviderRouting/ProviderAccountCapabilityCatalog.cs)
takes order execution only from the registered gateway and balances and positions from
`IBrokeragePortfolioSync`. Declare optional observations on the concrete reader with
[`BrokerageAccountReads`](../../src/Meridian.Infrastructure/Adapters/Core/BrokerageAccountReadsAttribute.cs).
For example, a portfolio reader that also delivers settled cash can add
`[BrokerageAccountReads(ProviderCapabilityKind.SettlementStatus)]`. Include reconciliation
only if the read supplies a reconciliation feed. Execution history and cash transactions
each require an explicit declaration and `IBrokerageActivitySync`. An incompatible contract,
instruction or unknown read in the attribute fails catalog construction.

The compatibility matrix in `ProviderAccountCapabilityDeclarationTests` checks the complete
sets below. Each brokerage row includes balances and positions. A gateway declaration
says nothing about live readiness or permission to trade.

| Family | Order gateway | Additional reads |
| --- | --- | --- |
| Alpaca | Yes | Executions, cash activity, reconciliation, margin debit and requirements |
| IBKR gateway | Yes | Executions, reconciliation, settlement, margin debit and requirements |
| Robinhood | Yes | Executions, cash activity, reconciliation, settlement, margin debit and requirements, securities borrow, borrow availability and collateral |
| SnapTrade, Schwab, IBKR Web | No | None |
| IB Flex statement | No | Same reads as Robinhood through an explicit statement contract |
| Plaid | No | Balances, cash transactions, bank statements and reconciliation only, without positions |

Bank and statement connectors keep explicit entries naming the backing type and contract.
For a known family an omitted account capability stays unavailable even if a generic provider
descriptor advertises it. Add a fixture to the matrix when extending the catalog.

These contracts do not all live in ProviderSdk. Follow the catalog's actual types and the current
source declaration rather than deriving a namespace from a project name. For example,
[`IMarketDataClient`](../../src/Meridian.ProviderSdk/IMarketDataClient.cs) lives in ProviderSdk
but currently declares namespace `Meridian.Infrastructure`.

The catalog also records `ISymbolResolver` and `IDataSource` compatibility surfaces. OpenFIGI's
resolver is not `ISymbolSearchProvider`; NYSE's compatibility history is not
`IHistoricalDataProvider`; hosted Polygon corporate-action ingestion is not the on-demand contract.
Do not advertise the six shared slots merely because a separate interface offers similar behavior.

## Architecture Decision Records

Preserve cancellation, bounded buffering, serialization, HTTP lifetime, and provider identity
requirements in the current implementation. `[DataSource]` discovery belongs to the `IDataSource`
compatibility lane; it is not a universal activation mechanism for every shared-contract adapter.
Traceability attributes do not replace registration, credential gating, or regression tests.

## 1. Streaming Providers (`IMarketDataClient`)

Read the [actual interface](../../src/Meridian.ProviderSdk/IMarketDataClient.cs) before implementing
it. It includes connection diagnostics and simulation identity in addition to lifecycle and
trade/depth subscription methods. Override metadata and diagnostics to describe supported behavior
conservatively; default metadata must not accidentally advertise unsupported operations.

Providers publish through their injected collectors/publishers, not an invented `GetEventsAsync`
method on `IMarketDataClient`. Preserve the real provider `Source`, venue/stream identity, and
provider sequence when available; do not manufacture an upstream sequence or disguise simulated
prices as observed market data. Implement cancellation and resource disposal across the entire path.

Connection readiness must reflect provider-specific authentication and subscription acknowledgments,
not merely an open socket. Test failed authentication, unsupported subscriptions, disconnect/reconnect,
and restoration of acknowledged subscriptions with deterministic fixtures.

### Streaming equity observations

On 2026-12-28 the public WebSocket greetings were **live-verified** on Alpaca's US equity
endpoints and on both the live and delayed stock hosts at Polygon and Massive. Authenticated
Meridian subscriptions remain **live-untested**. The scenarios below are **synthetic-verified**.
The [offline fixtures](../../tests/Meridian.Tests/Infrastructure/Providers/StreamingObservationIntegrityTests.cs)
exercise the same adapters, event envelopes, admission, WAL recovery and storage used by the host.

#### Check a stock stream without trading

Use the [read-only probe](../../tools/providers/check-stock-stream.cs) from the repository root
with .NET 10. Set `ALPACA_KEY_ID` and `ALPACA_SECRET_KEY` or `POLYGON_API_KEY` through the
runtime's secret settings. The probe reads only those variables. Run one at a time when the
account has a free stream connection. A connection limit does not prove a feed denial.

```sh
dotnet run --file tools/providers/check-stock-stream.cs -- --read-only alpaca iex all
dotnet run --file tools/providers/check-stock-stream.cs -- --read-only polygon delayed quotes
```

Select exactly one feed and one channel group (`trades`, `quotes`, `bars` or `all`). The
[Alpaca stock API](https://docs.alpaca.markets/us/docs/real-time-stock-pricing-data) routes
`iex`, `sip` and `delayed_sip` through `v2` and `boats` and `overnight` through `v1beta1`.
OTC remains available to the historical adapter subject to subscription. Production sockets
exclude the synthetic test feed. For [Polygon/Massive](https://massive.com/docs/websocket/quickstart)
choose `live` or `delayed`. Access to individual channels can differ.

The probe uses one SPY subscription group and the real market-data adapters. It opens no
brokerage session and writes no market events or account settings. Alpaca bar requests include
trades, corrections, cancellations and the three bar channels. Polygon requests both second
and minute aggregates. The probe waits up to 15 seconds for delivery, or 75 seconds with bars.
When the last required channel arrives, it finishes processing that entire message before
rechecking acknowledgment and rejection counts. The `delivered` field records whether all
required channels supplied timely observations. A later malformed row in that same message
still fails the check. The clock comparison shifts the observation window back
15 minutes on delayed feeds. A late revision, daily partial or old snapshot alone cannot prove
timely delivery. Check the host clock before interpreting a quiet window.

| Exit | Evidence |
| --- | --- |
| 0 | The provider acknowledged the requested channels and Meridian observed each expected tick or bar type in the sampling window. |
| 1 | A connection, acknowledgment, parsing, data quality or feed identity check failed. An unconfirmed subscription alone cannot establish the reason. |
| 2 | The arguments or required credentials were missing or invalid. No connection was attempted. |
| 3 | The subscription was acknowledged. At least one expected observation was missing or outside the window. |

The probe reports channel timestamps and control state. Keep run output private. A positive REST
response, an authenticated WebSocket and a channel acknowledgment answer different questions.
None of these establishes complete historical coverage or access for another credential.

On explicit disconnect, the shared WebSocket manager stops dispatching new observations
and allows a pending read to receive the peer's close reply. The default shutdown budget
is ten seconds. An earlier caller cancellation, a blocked write or an unresponsive peer
can force an abort. A frame still decoding on the old socket cannot establish activity
or readiness for its replacement. [Loopback tests](../../tests/Meridian.Tests/Infrastructure/Resilience/WebSocketReceiveLifetimeTests.cs)
cover rejection during initialization and delayed frames during reconnect.

Stream diagnostics retain the legacy `Entitlement` label. Alpaca fills it from configuration.
Compare `RequestedSubscriptions` with `AcknowledgedSubscriptions` on the observed stream.
Each count refers to local subscription IDs. A request counts as acknowledged only when
the provider has confirmed all its required channels. Two zeros do not establish a grant.
Null counts mean this adapter did not observe the stream. `LastControlRejection` records
a classified refusal for this connection, without the server's message or a guessed plan.

The `rejection` field reports recognized control responses. Alpaca's
[error codes](https://docs.alpaca.markets/us/docs/streaming-market-data) distinguish
insufficient subscription (409), symbol limit (405), connection limit (406) and failed
authentication (402). Polygon's `not_authorized` identifies an access refusal without naming
the plan. A missing rejection or `None` provides no evidence of access.

For [historical trades](https://docs.alpaca.markets/us/reference/stocktrades-1)
and [quotes](https://docs.alpaca.markets/us/reference/stockquotes-1), Meridian sends
the original bounds in UTC on every page, including up to seven fractional digits.
Rounding both bounds down to whole seconds can make a short interval look empty.
Both bounds are inclusive. A record even one nanosecond past the end invalidates
the result. To establish no activity, the response must contain a symbol map, and
the last page must supply a null continuation token. A 404, duplicate keys,
repeated symbol groups or a blank token cannot establish an empty interval.

#### Official equity prices on the trades route

Alpaca and Polygon/Massive send some price announcements on their stock
trades channels. The [Alpaca bar condition table](https://docs.alpaca.markets/us/docs/market-data-faq)
and the [Massive stock glossary](https://massive.com/glossary/conditions-indicators)
identify three reports that do not contribute to execution volume.

| Alpaca stock condition | Massive stock modifier | Evidence |
| --- | --- | --- |
| `Q` | `16` | Market center official open |
| `M` | `15` | Market center official close |
| `9` | `38` | Corrected consolidated close |

The codes are provider and asset specific. On Alpaca tapes A, B and C,
the opening trade `O` and closing trade `6` remain executions. An exchange
code of `Q` has no bearing on the condition. On Massive the stock modifier
`9` is a cross trade. The auction modifiers `8`, `17`, `18` and `19` remain
executions. A report can have zero size or repeat the full auction size.
Neither form contributes to notional, simulated fills or order flow.
An ordinary stock execution must still have positive size.

Massive trades and official prices share one ticker sequence per trading date
on each stock feed. The live and delayed readers keep separate positions in
that sequence. Both can retain the same publication. A chart rejects overlapping
feeds in the same bar. Only the selected feed contributes to the active
session. At equal timestamps the live stock feed
takes precedence. Older prints remain available for replay. A handoff starts
a new rolling window and session view without erasing the sequence that
guards each feed against duplicate delivery.

An official price must pass the live trade clock checks before it can advance
the ticker sequence. A rejected announcement leaves an integrity event.
Alpaca corrections, cancellations and partial daily bars also respect the
configured future clock limit. An old execution time or the start of a
partial day cannot establish a late delivery on those channels.
The connection's `DataQualityRejections` and the provider metric
`mdc_provider_data_quality_rejections_total` count decoded observations
that fail the shared validation checks. Each failed observation counts once
even when several checks fail. Warnings alone do not block a publication.
The connection count covers that client across reconnects. Prometheus adds
each client's observed increases to its provider total, including the first
reading from a replacement client. Check this count alongside `ParseFailures`
before concluding a subscription delivered usable data.

Missing or unreadable event types count as malformed rows. Each such row
leaves coverage evidence and later valid observations in the same message
can still pass. Both adapters ignore unfamiliar, well-formed event types.
The full control scan comes first. A malformed financial row cannot hide
an explicit refusal that follows it in the same message.

On a stream the report has its own `EquityPriceReport` event. The historical
result puts it in `PriceReports` and excludes it from `Trades` and
`TotalCount`. Both kinds of row count towards the requested limit and
instrument coverage. Check the continuation token even when the page
contains only reports. For Massive, check each instrument's coverage for
truncation. A page of reports cannot certify an empty market. Massive
reports retain the exact decimal amount when supplied, native sequence,
exchange reference and separate participant, reporting facility and SIP clocks.

Report time is the publication clock. A corrected close just after the
evening boundary cannot establish an execution in the new session. A
report alone does not authorize revising OHLC. Use the provider's
versioned bars for that comparison. Effective trade replay excludes
identifiable legacy reports, order-flow summaries linked by source and
cause, and potentially affected ten-second rolling summaries. A summary
received before the report stays available. Raw replay and earlier seals
are unchanged.

An older correction could also replace an execution with a positive-size
official price. An effective or receipt-ordered read withholds that legacy
summary and subsequent summaries that could include its quantity. The
rolling window starts at the original execution time. A change can only
apply once all links back to that execution are available. Use the latest
required receipt, including its monotonic reading when UTC times tie.
If a filter omits the original, the
reader conservatively checks the window following the correction itself.
New Alpaca amendments carry the recognized `CorrectedPriceReport` kind
so their correctly computed summaries remain available. This derived
classification leaves the source amendment identity unchanged.

Previously exported statistics require separate recomputation. The
backtest clock ignores price reports and derived order-flow summaries
with a cause ID. Only the underlying activity can establish coverage.

#### FINRA trade IDs on tape C

The [UTP specification](https://www.utpplan.com/DOC/UtpBinaryOutputSpec.pdf)
defines the trade ID within a participant, sub-market, symbol and session.
On the SIP and delayed SIP feeds, venue `D` identifies FINRA. For tape C,
two sub-markets can use the same ID in one second. Keep a supplied `f`
code verbatim, including a single space for the ADF. The
[Alpaca stock stream](https://docs.alpaca.markets/us/docs/real-time-stock-pricing-data)
does not guarantee that field. Its absence proves nothing about the facility.

When `f` is missing, Meridian distinguishes ordinary prints by their
original SIP timestamp, including the final two nanosecond digits when
available. Copies at the same clock with matching economics can be
redeliveries. A conflicting quantity, price or overlapping mix of qualified
and unqualified prints cannot prove additional volume. The same ID at a
known facility retains its normal uniqueness checks. Other venues, tapes
and feeds keep their existing rules.

A legacy receipt without the last two clock digits can be matched to one
identical print in that tick. A receipt-ordered replay keeps the original
receipt and its precision. Only a restated view can complete the clock
from another copy within the cutoff. A ledger written by a build that
stored sub-tick clocks without including them in the UTP key can admit an
extra raw copy on upgrade. The effective view counts the execution once.
Do not use a coarser fallback key to discard a second distinct print.

QuantScript and Lean stage each requested UTC day by execution time.
They check adjacent receipt partitions for legacy envelopes that cross
midnight. A redelivery can complete a missing clock even if a separate
facility's print appears between the copies in the archive. It preserves
the first receipt for ordering equal execution times. Remaining ambiguity
blocks the series or ZIP. A live reader cannot use this later evidence.
QuantScript exposes the final two digits as `NanosecondRemainder`. Lean
writes a nine-digit UTC fractional second when those digits are nonzero.
The Lean preview counts matching source rows before redelivery and
amendment resolution. Only the finished ZIP contains the restated series.

A correction's publication clock cannot identify the original execution.
If a UTP amendment and the affected print cannot be matched to the same
sub-market, keep the evidence unresolved. Withhold ambiguous candidates
from the effective tape. The live collector records an integrity event.
Charts, QuantScript trade series and Lean exports stop when an ambiguous
change could alter the quantity. A historical update lacking
the required facility or native trade ID blocks effective replay. Never assign a reporting
facility using price, size or the order in which the messages arrived.

Meridian numbers rows afresh on each Alpaca retrieval. For these ticks the
persistent ledger checks the requested feed, source instant and observed content.
A trade also carries its trading date and native identity when supplied. A print
without an ID, venue or tape gets a distinct arrival ID that survives replay. Historical
quotes include both venues, conditions, tape and the reported size unit.
The feed records the request and says nothing about a live subscription.

Old archive rows stay unchanged. Legacy rows without a feed stay unattributed.
A sequence-only ledger entry cannot prove the new tick is already durable, so
replaying an old log across this upgrade can retain another copy. Check the
archive for coverage gaps from older acquisitions before using it for research.
Effective replay, time-series alignment and Lean exports collapse matching native
trades. They reject conflicting economics, mixed feeds in a session and ambiguous
overlaps. Separate feeds before running those projections. Changing the display
time zone or crossing a UTC file boundary does not reset a native trading date.
If trades at an interval's first or last nanosecond give different prices, the
alignment service cannot establish the open or close from Alpaca's local row numbers.

The [Alpaca historical trade schema](https://docs.alpaca.markets/us/reference/stocktrades-1)
defines an optional `f` field from December 14, 2026. Preserve this SIP reporting
facility code verbatim. A single space denotes FINRA ADF. A missing code gives
no facility evidence. The optional `u` field reports an update to a trade.
Raw history and retrieval counts include these observations. In a financial
view, `canceled` and `incorrect` retire matching originals, and `corrected`
is an effective print. The field provides no link to another native ID.
Never infer one from price or timestamp. A replay cutoff uses the retained
receipt time, so a later invalidation cannot change an earlier view.

Alpaca's [latest bars](https://docs.alpaca.markets/us/reference/stocklatestbars-1) accept
`delayed_sip` and `overnight`. Its v2 range APIs reject those feed names, regardless of
the observation's age. [Select a separate historical feed](../reference/appsettings-schema.md)
before testing reconciliation. Access to older SIP data cannot certify real-time SIP.

The stock daily endpoint labels bars at New York midnight. For each bounded
request Meridian resolves both calendar boundaries in that zone and sends
UTC instants through the last 100 ns tick of the final day. The interval may
cross a daylight-saving change. A daily response must start at the corresponding
midnight, including for an accounting mark. If the end is open, Alpaca sets
its feed cutoff. A daily label alone does not establish the session populations
behind OHLC, volume or VWAP. Store the feed, trade count and VWAP separately
when supplied. A change to any of those measurements is material to research.
An IEX minute containing only odd lots can have trades and quotes without an
emitted minute bar. [Alpaca's aggregation rules](https://docs.alpaca.markets/us/docs/market-data-faq)
allow volume to change without a price update. Preserve the daily measurement.
Summing emitted minutes cannot establish daily volume or trade count.

For option pricing, check the underlying stock trade independently of the options feed.
[Alpaca identifies IEX by exchange code `V`](https://docs.alpaca.markets/us/docs/market-data-faq).
When a latest-trade response to an IEX request supplies a different or invalid `x`, Meridian
reports `underlying-exchange-mismatch` before selecting strikes or returning an option quote.
SIP can include multiple venues. Older responses that omit `x` remain readable but provide
no independent venue confirmation. The original sale timestamp still determines age.

For option snapshots with acquisition evidence, the ledger identifies the
complete quote or chain receipt. Replaying a receipt is idempotent. Another
read can have different underlying prices, trade evidence or Greeks at the
same quoted instant. Alpaca's rho is optional and retains the provider's units.
Preserve both quote venues, the last trade venue and contract count, and
the native conditions independently. A single ASCII space can be reported
as an option condition. It must remain distinguishable from an omitted code.
An unclocked change in a model output cannot advance the source quote clock.
Receipt-ordered option replay waits for the latest recorded receipt across
the envelope, contract, underlying, quote, trade and day. This rule also
applies to each constituent of a chain, including older records with only
component receipt times. A cutoff excludes an observation with no receipt.

Alpaca's [stock quote REST schema](https://docs.alpaca.markets/us/reference/stockquotes-1)
reports sizes in shares from November 3, 2025, and round lots before that Eastern date.
The [stock WebSocket guide](https://docs.alpaca.markets/us/docs/real-time-stock-pricing-data)
still describes round lots. Meridian preserves each reported number and the unit documented
for its interface. Confirm the unit with the vendor before comparing across interfaces.
An absent side or crossed historical quote cannot supply a usable midpoint or spread.
Alpaca timestamps must carry an offset. Meridian truncates the base clock to 100 ns
at ingestion, so a publication cannot round into the following minute or trading date.
Streaming trades and quotes retain the final two digits as `nanosecondRemainder` in their
origin. Historical trades and quotes carry the remainder directly on the payload.
Effective event-time projections order those digits before breaking ties. Raw stream
reads preserve delivery order within a tick, and a receipt-based backtest cannot use
an earlier source clock to see a later receipt. A correction inherits the original
execution clock. The native trade identity remains stable across the upgrade.
An earlier copy without the last two digits can use them from a matching redelivery
within the cutoff. A reported zero is explicit, so it conflicts with a different
reported value. Raw copies keep their own evidence.
Trade-direction inference compares the final digits at both edges of the 250 ms
freshness window. A quote one nanosecond after the trade or one nanosecond too old
cannot establish its direction.

[Massive stock sale conditions](https://massive.com/glossary/conditions-indicators) are
separate from trade direction. For example, code 29 corresponds to `R`, the seller's
settlement terms in the [UTP specification](https://www.utpplan.com/DOC/UtpBinaryOutputSpec.pdf).
Alpaca and Polygon retain the sale conditions. Neither infers an aggressor from the
current book for those settlement terms or sold-out-of-sequence prints. For ordinary
prints, a quote must predate or coincide with execution when a participant time is
available. Crypto `XT` conditions 1 and 2 explicitly indicate direction.

#### Check asset-specific delivery

The stock probe cannot verify options, crypto or news. On 2026-12-28 Meridian received
the public greetings for OPRA, news and all three crypto locations on production and
sandbox. Only the greeting was **live-verified**. Authenticated delivery remains
**live-untested**. Keep channel access evidence separate for each endpoint.

The Alpaca factory selects the crypto stream when every configured symbol declares
`InstrumentType.Crypto` with a compatible security type. Use pairs such as `BTC/USD`.
The crypto preset sets both `Crypto` and `CRYPTO` and preserves the separate equity
feed choice. A slash in a legacy stock symbol cannot change the selected endpoint.
Use separate asset-specific adapters for mixed watchlists, options and news.
On a running client, Meridian checks the requested assets before removing existing
subscriptions. Restart the collector to switch to a different asset endpoint.

Day Trader on Alpaca requests stock trades and best quotes. Set `SubscribeQuotes`
on the client and `SubscribeDepth` on the symbol to receive best quotes. These
level-one requests do not register a depth book. First-time Alpaca setup defaults
to IEX unless a feed is supplied. Credentials alone cannot establish SIP access.
Use the read-only probe to check the configured feed and channels.

* [Alpaca options](https://docs.alpaca.markets/us/docs/real-time-option-data) use
  `/v1beta1/opra` and `application/msgpack`. Meridian decodes the complete binary
  frame before applying the control checks. Stock, crypto and news connections
  expect text frames. The configured options stream requires an explicit OPRA
  selection. No refusal can silently switch the source to indicative data.
* An OPRA trade can lack a native ID and sequence. Two identical arrivals may
  represent two prints. The collector retains both, stamps each once and suppresses
  a replay of the stored event. A fresh network delivery cannot be classified as
  a duplicate from those fields alone. Quote sizes count contracts.
* [Crypto](https://docs.alpaca.markets/us/docs/real-time-crypto-pricing-data) uses
  `/v1beta3/crypto/{loc}`. Preserve the location, pair separator, taker side and
  decimal quantities. Use `Trade.Quantity`, `BidQuantity` and `AskQuantity` for
  research. Whole-unit compatibility fields can be zero for a positive size.
  Do not assume a location will always correspond to the same exchange.

The [asset fixtures](../../tests/Meridian.Tests/Infrastructure/Providers/StreamingObservationIntegrityTests.Assets.cs)
cover the retained values and replay. The [loopback tests](../../tests/Meridian.Tests/Infrastructure/Providers/AlpacaConnectionReadinessTests.Control.cs)
exercise binary framing, rejected controls and subscription acknowledgments offline.

#### Check the configured Polygon or Massive asset

Each adapter instance uses one asset endpoint. On 2026-12-28 both domains returned
public greetings on the live stock, option, crypto and forex routes. Delayed stock
and option routes also responded. The four delayed crypto and forex URLs returned
HTTP 404. Meridian rejects unsupported routes before authentication. These checks
**live-verified** reachability only. Authenticated delivery is **live-untested**.

| Feed | Meridian symbol | Wire channels | Measurement |
| --- | --- | --- | --- |
| [Stocks](https://massive.com/docs/websocket/stocks/trades) | `SPY` | `T`, `Q`, `A`, `AM` | Equity prints, top of book and trade bars |
| [Options](https://massive.com/docs/websocket/options/quotes) | Compact OCC identifier | `T.O:`, `Q.O:`, `A.O:`, `AM.O:` followed by the identifier | Contract counts and separate bid and ask venues |
| [Crypto](https://massive.com/docs/websocket/crypto/trades) | `BTC/USD` | `XT.BTC-USD`, `XQ.BTC-USD`, `XAS.BTC-USD`, `XA.BTC-USD` | Decimal quantities in base units, venue-specific quotes and a separate provider receipt timestamp |
| [Forex](https://massive.com/docs/websocket/forex/quotes) | `EUR/USD` | `C.EUR-USD`, `CAS.EUR-USD`, `CA.EUR-USD` | Prices only. Separate exchange identifier and no displayed sizes |

Enable `SubscribeQuotes` on the client and `SubscribeDepth` on a symbol to request its
top of book. Meridian exposes no L2 book for these feeds. `SubscribeAggregates`
adds second and minute channels to a trade subscription or to the quote subscription
for forex. Acknowledgment must cover every requested channel, including after reconnect.
Use slash-separated pairs and bare compact OCC symbols in watchlists and retained queries.
Only the subscription layer translates provider-specific wire names.

If no symbols are configured, the stock collector requests SPY only on enabled
trade and quote channels. Supply explicit symbols for options, crypto and forex.
Use the provider's `SubscribeAggregates` method directly for standalone bars.
The ordinary collector requires the accompanying trade channel or forex quotes.

When coordination is enabled, one collector at a time requests the initial
trade and quote pair for a symbol. Each channel retains its own lease. A refused
request releases that lease for retry. If cancellation interrupts removal, retry
the change on the same collector so it can finish releasing the original handle.
The [coordination tests](../../tests/Meridian.Tests/Application/Coordination/SubscriptionOrchestratorCoordinationTests.cs)
exercise these transitions. A local handle never certifies provider acceptance.

[Forex aggregates](https://massive.com/docs/websocket/forex/aggregates-per-minute) use
quotes. Preserve raw `v` in `QuoteActivity`. Use `TradedQuantity` for financial work.
It is null for these bars, and `SizesUnavailable` marks the corresponding quotes.
If the FX source omits `e`, the channel duration determines the window end and
`EndTimeDerived` records the inference. A supplied end must agree with the channel.
The published option and crypto per-second examples span a minute. Meridian rejects
those two inconsistent windows and retains valid neighboring observations.
The [offline fixtures](../../tests/Meridian.Tests/Infrastructure/Providers/StreamingObservationIntegrityTests.PolygonAssets.cs)
exercise subscription ownership, route validation, channel proof, units and replay.

#### Select a publication without changing history

Use `AggregateRevision.From(event)` on a streaming aggregate. A window groups source, effective
instrument, feed, timeframe and UTC start. Its content digest covers the exact financial fields,
end time, available measurements and partial status. A provider revision token can identify a
new publication that restores an earlier value. The retained event identity also includes the
original receipt clock. The receipt is never used to turn a reconnect into a fresh revision.
The backfill branch continues to use a batch revision and canonical row hash.

[Massive minute aggregates](https://massive.com/docs/websocket/stocks/aggregates-per-minute)
supply a window rather than a monotonic revision token. In its absence a return to previously
seen identical content is indistinguishable from a redelivery. Meridian chooses the first
receipt of each distinct content version, then the most recent distinct version at the cutoff.
For example, closes 25.00, 25.10 and 25.00 with volumes 1,000, 1,500 and 1,000 select 25.10 and
1,500. An existing window-only ledger entry does not prove which version was retained. The first
publication after upgrade can therefore produce one additional raw copy. Derive current values
before aggregation. Preserve the raw files when reproducing earlier research.

* Plain `JsonlReplayer` reads all retained events. Set `EffectiveObservations = true` to select
  the current financial observations, or add `KnownBy` to require proven receipt by that time.
  A missing legacy receipt provides no such proof. Partial daily bars stay out of this view.
* Set `OrderByReceipt = true` for a causal simulation. Do not combine this with the restated view.
  Source times remain on payloads. Equal receipt ticks use the recorded monotonic order within
  each symbol before file position.
* Sealing and physical writes share a cross-process lease. Later observations rotate into a new
  file and leave the sealed bytes untouched. An already verified replay can pin its partition
  list. A future replay that discovers an unsealed partition fails closed. Seal the wider scope
  under a new working-set ID to include the revision.

#### Retain Alpaca quote conditions

Alpaca reports an array of stock quote conditions in `c` and a text tape in `z`. The quote
origin keeps them as `rawConditions` and `tapeCode`. Two updates with the same timestamp,
prices and sizes can differ in either field. Meridian retains both and suppresses a repeated
copy of either. A legacy quote without these extensions keeps its existing identity. Its missing
metadata cannot prove whether a later, more complete update is a duplicate. A zero price
withdraws that side of the book. Neither midpoint nor spread is available on a one-sided quote.

Deploy the adapter, contracts, ledger and Meridian.Core serializer from the same build.
An older source-generated serializer can omit these fields during persistence. Check a
round trip before admitting retained observations for condition or tape research.

For Alpaca and Polygon quotes with native origins that share a timestamp, a provider sequence can prove a new
publication. Without that sequence, the active book keeps the latest distinct observation.
For example, bids of 24, 25 and a replay of the original 24 at the same timestamp leave 25
on screen. A withdrawn side stays unavailable until a later time or an advancing sequence
establishes a replacement. Once the clock advances, the same bid can be a new observation.

An identical retry can recover a rejected write. While a quote awaits admission, monitoring
can show the raw observation, but it cannot establish an executable price or trade direction.
A conflicting retry or a lower sequence from that feed at the same time generates integrity
event 1004. Recording the conflicting price would make replay disagree with the live book.

#### Apply trade changes once

[Alpaca equity streams](https://docs.alpaca.markets/us/docs/real-time-stock-pricing-data)
send `c` and `x` with `t`. A correction joins an immutable original and replacement across the
source, symbol, feed, session, exchange, tape and native ID. A cancellation or error retires the
effective print. An unmatched, conflicting or cyclic chain remains unresolved. Only an effective
print contributes to volume and VWAP. Replacing 1,000 shares at 25.00 with 800 at 24.75 changes
notional by −5,200. A second delivery makes no further change. A correction cannot inherit
an aggressor inferred from the original price. Reject an equity trade without a positive
native ID before updating the session. A derived order-flow snapshot refers to the native
print or amendment that caused it. Two cancellations can update the same rolling window
and share a timestamp without losing the second snapshot. The active collector retains original trades
and an index for the current session of each amendable symbol and feed. Provide capacity for
that population. Prior-session changes remain replay evidence.

From the evening of December 6, 2026, [Alpaca's reporting day](https://docs.alpaca.markets/us/docs/nms-exchanges-235-overnight-dec-6-2026-faq)
rolls at 20:00 Eastern from Sunday through Thursday. NMS trading joins the session at 21:00.
Use one date for a print and its changes across midnight. Effective replay recognizes the
earlier calendar-date encoding for that evening interval and collapses equivalent redeliveries.
Raw replay preserves the recorded date and identity. Earlier sessions retain their original dates.

`Alpaca.SubscribeBars` adds `b`, `u` and `d` channels to the trade request when enabled.
Daily updates are partial. `Polygon.SubscribeAggregates` includes both `A` and `AM` with trades.
Select one resolution before summing any interval. An absent aggregate alone cannot establish
an outage.

If the publisher declines a valid stock bar, both adapters attempt to record
the symbol, source, timeframe and window start in an integrity event. The
parser continues with the following message. A full queue can also decline
the notice. Check pipeline drop metrics and the drop audit when investigating
missing updates. A parse failure count of zero does not establish full coverage.

#### Compare a retained chart with a provider bar

Meridian's trade chart uses every effective stored execution for prices, volume, count
and VWAP. Alpaca can apply a different eligibility rule to each measurement. In a minute
with an odd lot of 10 shares at 26 followed by 1,000 regular shares at 25, both views
can report 1,010 shares and two prints. The chart opens at 26 and its VWAP is
25,260 ÷ 1,010. A provider bar that excludes condition `I` from prices and VWAP opens
at 25 with a VWAP of 25. An odd-lot-only minute can have prints without a bar.

Compare a single feed and time window after applying revisions and cancellations.
Keep the [two measurements](../../tests/Meridian.Tests/Infrastructure/Providers/StreamingObservationIntegrityTests.Chart.cs)
separate. Check conditions and eligible trades before treating a difference as a gap.

#### Preserve native measurements

| Native evidence | Interpretation |
| --- | --- |
| [Massive trades](https://massive.com/docs/websocket/stocks/trades) | Keep SIP time, participant time, TRF time, reporting facility, tape, trade ID and ticker sequence separate. Sequence gaps can be normal. |
| [Exchange directory](https://massive.com/docs/rest/stocks/market-operations/exchanges) | Retain the resolved record and page digest. The offline snapshot is labeled separately. ID 1 is XASE. ID 4 is FINRA reporting, with no inferred execution MIC. Unknown IDs remain unresolved. |
| [Fractional quantities](https://massive.com/blog/massive-now-returns-fractional-share-precision) | Preserve `ds`, `dv`, `dav` and [REST](https://massive.com/docs/rest/stocks/trades-quotes/trades) `decimal_size` as decimals alongside reported integer fields. Use `Quantity` for calculations. Fractional evidence never upgrades a legacy observation. |
| [Equity quotes](https://massive.com/docs/websocket/stocks/quotes) | `bx` and `ax` identify independent sides. An absent pair withdraws the side. A fully withdrawn BBO has no midpoint or spread. Preserve the reported sizes as round lots before 2025-11-03 and shares from that date. Use the source timestamp and a caller-selected maximum age for freshness. |
| [Overnight trade dates](https://massive.com/blog/us-equities-move-to-23-5-trading) | From Sunday 2026-12-06 at 21:00 New York time, Sunday through Thursday evenings belong to the next trade date. Midnight does not reset a session. Use the trade date in custom-bar requests and the previous evening's opening for the daily and split boundary. Daily volume covers the full session. Daily prices and VWAP cover regular hours. |

#### Admit subscriptions and failures

A failover candidate publishes control traffic while waiting for all requested channel
acknowledgments. Its financial messages produce integrity receipts with code 1012 and a digest
until the transition commits. A denied, timed-out or disconnected request cannot close the
switch successfully. The switch marker discloses the uncertain interval. Historical recovery
requires separate evidence. A quiet but acknowledged market remains subscribed.
Alpaca and Polygon use WebSocket PING/PONG control frames to detect a broken transport. Their
active counts require acknowledged channels. Duplicate control fields invalidate the proof.
Polygon requires the initial `connected` status before sending credentials and `auth_success`
before requesting the optional exchange directory.
Alpaca must also confirm each equity trade symbol on both automatic channels, `corrections` and
`cancelErrors`. A later subscription snapshot can revoke this proof. Missing channel lists can
keep a legacy connection open but cannot prove full coverage for a handoff.
A malformed Alpaca financial element produces code 1011 with a safe reason and leaves other
elements in the frame eligible. Control acknowledgments still undergo whole-frame validation.

#### Read US equity market status

Use `PolygonHistoricalDataProvider.GetEquityMarketStatusAsync` for the
[provider's current state](https://massive.com/docs/rest/stocks/market-operations/market-status).
The market may be `extended-hours` during any of three sessions. Use the nullable overnight
flag to distinguish a reported overnight session. Receipt and server clocks are separate.
An omitted flag stays unknown. A closed market carries no active trading date. Do not use this
status as an exchange calendar, trading permission or proof of streaming coverage.

#### Compare live minutes with retained history

Call `HistoricalBackfillService.ReconcilePolygonMinutesAsync(storage, symbol, from, toExclusive)`
with aligned, completed UTC minute boundaries in a single US equity trade date. Set
`delayedFeed: true` only for a delayed subscription. The existing Polygon acquisition path reads
the raw minute population for that session under its request budget. The comparison selects the
requested half-open interval. A raw historical row can agree with the selected publication,
match an earlier revision, or disagree. An integer historical volume cannot establish exact
fractional agreement. The receipt reports which optional measurements were actually compared.

Only complete, unadjusted and undelayed page evidence can distinguish no eligible activity from
a missing capture. Every received row must be admitted or accounted for as an identical duplicate.
An out-of-session response cannot establish that a minute was empty. Review a missing streaming minute against the original tape and target that
minute for recovery. Reacquire incomplete history before concluding there was a gap. Retrieve
the retained report with `StreamingMinuteReconciliation.ReadAsync(storage, receipt.Digest)`.
It includes the acquisition, publication identities, discrepancy samples and per-minute recovery
reasons. Reconciliation never overwrites observations, authorizes a trade, or automatically
promotes a closing price.

#### Research, execution and storage boundaries

* A receipt-order backtest keeps prior decisions and fills. A correction can replace the latest
  mark or retire it. A revision cannot generate another fill and an aggregate cannot consume a
  Day order's first executable opportunity. Portfolio valuation and current strategy availability
  remain distinct. Only an eligible fill model receives an order. An aggregate without a proven
  feed and receipt, or one still marked partial, cannot establish backtest coverage.
* Queue rejection of a withdrawal, correction or cancellation can retire an affected executable
  price and its evidence. It cannot supply a new mark. On retry, the same native amendment is
  still eligible for admission. A rejected or stale item cannot trigger a fill.
* Snapshot capture time orders trade and session replacements in the workstation. BBO time and
  comparable sequence numbers order quote availability independently. A cancellation may leave
  an empty last trade or reveal an earlier one without moving the BBO.
* For time-series alignment, select a single source resolution and a compatible price basis.
  Compare the resulting series with at least one other provider. The observation retains its
  source line and the correction chain. Exchange and reporting facility distinguish native IDs.
  Original receipt order breaks Alpaca execution-time ties across exchange-local IDs.
* PostgreSQL exports preserve the event text and checked line digest. Read numeric quantities in
  `meridian_observation_measurements_v2`. The nullable exact fields establish whether extra
  precision is supported. Reimporting an unchanged line is idempotent. A raw portable package
  retains original and amendment events. The standalone PostgreSQL loader reads `observations.csv`
  beside `create_tables.sql`. Lean exports a corrected trade projection. Both use inclusive
  UTC dates from individual observations. Legacy offset-free ISO timestamps are interpreted as UTC.
  A timestamp with no identifiable day fails the export. Lean stages one symbol and type in
  temporary day files before deduplicating, so allow space for the uncompressed inputs.
  Integer-only execution interfaces must decline unsupported quantities
  to prevent silent rounding in fills.

#### Read-only binary and KPI research

[Massive's binary and KPI listings](https://massive.com/blog/binary-options-and-kpi-options-expand-massives-options-data)
use existing options endpoints. `PolygonOptionsChainProvider.GetBinaryResearchContractAsync`
requires a single exact native ticker. The separate observation validates the cash leg, contract
right, encoded expiry and strike. Supported cash amounts are USD 100 for equity binaries and
USD 1 for KPI binaries. The provider price is quoted per dollar of payout. KPI thresholds
multiply the listing strike by its scale in the stated metric and period.

`IndicativePayoutUsd` returns an unresolved result for ties, unsupported evidence, mismatched
identity, or evidence unavailable at the cutoff. A KPI report can arrive early, but an outcome
requires the expiry date to have arrived. An equity observation requires an official close instant
on the expiration date, no later than the evidence became available. The caller supplies the
retained document hash, close instant where applicable and reported observation. No automatic settlement feed, probability calibration, standard
option pricing, exercise, position, accounting or order route is enabled. The standard resolver
continues to decline nonstandard contracts. The [research fixtures](../../tests/Meridian.Tests/Infrastructure/Providers/StreamingObservationIntegrityTests.Research.cs)
and [binary reference tests](../../tests/Meridian.Tests/Infrastructure/Providers/PolygonOptionsChainProviderTests.cs)
are synthetic. Vendor access and settlement compatibility remain live-untested.

## 2. Historical (Backfill) Providers (`IHistoricalDataProvider`)

Use the current
[`IHistoricalDataProvider`](../../src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs)
and existing family implementations. `BaseHistoricalDataProvider` provides shared HTTP/backfill
behavior where appropriate; preserve its validation, pacing, and error semantics rather than
copying an incomplete stand-alone HTTP example.

Implement `GetDailyBarsAsync` and only advertise extended capabilities that the adapter actually
implements. Default quote/trade/auction methods can return empty results; this is not evidence that
those capabilities work. Preserve `IsSimulated` and per-bar provenance through composite providers.

Corporate-action adapters should implement `ICorporateActionProvider.FetchWithOutcomeAsync`, returning explicit coverage and sanitized failure metadata. `Complete` describes the adapter's supported request scope, not release certification. Preserve usable observations from a partial fetch without claiming complete coverage; propagate caller cancellation. Collection-only implementations remain compatible but default to `Unknown` coverage, including empty results. Ingestion exposes these outcomes separately from the retained-evidence and approval gates.

Define interval, timestamp, adjustment, symbol, ordering, pagination, and empty-result semantics.
Test authentication failure, throttling, malformed rows, incomplete pages, and cancellation distinctly
from a verified empty response. Repository pacing values are not a guarantee of commercial quotas.

### Historical price bases

Readers select one version per provider, feed, price basis and session. They
retain corrections to raw bars and require a complete download to replace an
adjusted history. A download split across providers or feeds, or one with
unrequested weekdays through its receipt date, cannot establish that coverage.
Use the provider's daily date convention at receipt, including New York dates
for Alpaca and the applicable overnight boundary for Massive. An incomplete
worker request disqualifies that job's refresh for the symbol even if requests
overlap. Stale or rejected rows cannot authorize an adjusted restatement.
When a calendar is available, a missing scheduled session also marks a daily
refresh incomplete even if the provider reported success. A scheduled closure
does not count as a missing session.
An omitted start or end date limits coverage to the first or last returned
session on that side. A known incomplete refresh records its start time,
series and row hashes. A bounded replay can then set aside newly introduced
adjusted rows even when an earlier conflicting session lies outside the
requested range. The original observations remain available. An independent
whole download can confirm an identical row without storing another copy.
When only part of a series was repriced, use the matching receipt or recorded
download to identify affected new sessions. The worker records the job start
because it can write sessions out of order. Older manifests without that time
cannot identify earlier arrivals as members of a later repricing. An unrelated
new session remains eligible. If a later request repeats a rejected price, its
recorded row hashes identify the affected job even when the writer suppresses
the duplicate. Before returning the earliest session, a backtest checks the
captured bars or sorted replay file for conflicting prices. This lets a Tuesday
conflict disqualify a new Monday from the same refresh. Both passes use the
same symbol, source, date and receipt limits. Only the replay counts exclusions.
Request a contiguous range including holidays if the provider skips closed days.
The benchmark uses the strategy's recorded receipt cutoff.

New research working sets include the download records used for this selection.
An empty list pins the absence of coverage. Older working sets with no such
field keep their original identity. They cannot establish which adjusted or
undeclared daily rows were eligible, even if only one version survives. Seal a
separate set with the required evidence to replay those rows. Raw daily history
does not depend on download records.

Use `HistoricalBar.Quantity` or `PriceBar.Quantity` for volume calculations.
The integer field stays available to older consumers. Missing `ExactVolume`
never certifies whole-share precision. Screens and indicators use the best
available quantity, and the whole-share simulator applies its participation
rate before rounding capacity down. Near an integer boundary, use the decimal
coefficients to avoid rounding a partial share up. A bar below one share cannot
support a whole-share fill. Participation and market impact use the reported
quantity. Strategy Builder's revised bars table shows the feed, trade count,
VWAP and measurement sessions when available. The review API sends exact
volume and the VWAP display value as decimal strings so the browser can
distinguish revisions beyond floating-point precision. This presentation
does not change stored observations or prior receipt hashes. A revision selected
within one series is not marked as used if the backtest would reject conflicting
feeds or measurements for that provider and session at the chosen cutoff.

`HistoricalBar.PriceBasis` describes the whole OHLC price set: `Raw`, `SplitAdjusted`,
`DividendAdjusted`, `FullyAdjusted`, or `Unknown`. It does not prove source authenticity, volume
units, adjustment vintage, currency, session identity, or accounting eligibility. Even matching
bases require compatible source methodology and adjustment horizons before cross-provider comparison.

`AdjustedHistoricalBar.PriceBasis` belongs to the primary OHLC fields; `AdjustedPriceBasis` belongs
to the optional adjusted OHLC fields. Primary fields are not implicitly raw. Never deduce either
basis from `AdjustedClose`, a split ratio, equality of prices, or the presence of optional fields.

- `ToHistoricalBar()` / `preferAdjusted: true` select the complete optional set when present,
  otherwise the complete primary set, retaining its declared basis.
- `ToHistoricalBar(preferAdjusted: false)` requires an explicitly Raw set.
- `ToHistoricalBar(HistoricalPriceBasis.X)` requires exactly that known basis. Unsupported requests
  throw; the conversion neither reverses adjustments nor fabricates missing components.
- Any partially populated optional OHLC set is refused when selected. Raw projection can still use
  a separately complete, explicitly raw primary set.
- Basis strings must name exactly one supported value. Compound enum strings, duplicate export
  declarations and contradictory flags are refused. Property-level converters keep this rule when
  callers install a generic enum converter.
- `IsAdjusted` is a legacy coarse flag. Known new bases derive it consistently and contradictory
  flags are rejected. Legacy JSON without `PriceBasis` stays Unknown even when its flag is false.

| Historical adapter | Primary OHLC basis | Optional OHLC basis / notes |
| --- | --- | --- |
| Alpaca | Exact requested mode | Raw, split, dividend, or fully adjusted for `all` / split-and-dividend modes; unrepresentable partial spin-off combinations are Unknown |
| Polygon | SplitAdjusted | SplitAdjusted; `adjusted=true` does not include dividends; contradictory response flags are rejected |
| Tiingo | Raw | FullyAdjusted |
| Yahoo Finance | SplitAdjusted | FullyAdjusted; ordinary history does not supply raw prices |
| Alpha Vantage | Raw | FullyAdjusted |
| Interactive Brokers | FullyAdjusted | Daily `ADJUSTED_LAST` request; no raw claim |
| Finnhub | SplitAdjusted | Daily stock candles |
| Twelve Data | SplitAdjusted | Request explicitly pins `adjust=splits` |
| Nasdaq Data Link | Unknown | Configurable datasets require dataset-specific verification; complete sets are selected atomically |
| Stooq / Robinhood / NYSE compatibility | Unknown | No verified retained adjustment declaration |
| FRED compatibility | Unknown | Economic-observation compatibility values are not original exchange prices |
| Synthetic | Unknown | Simulation remains separately declared; the model does not establish a verified market-price basis |

Documented vendor semantics: [Polygon/Massive](https://massive.com/knowledge-base/article/is-massives-stock-data-adjusted-for-splits-or-dividends),
[Alpaca](https://docs.alpaca.markets/us/reference/stockbarsingle-1),
[Tiingo](https://www.tiingo.com/documentation/end-of-day),
[Yahoo](https://help.yahoo.com/kb/SLN28256.html),
[IBKR](https://www.interactivebrokers.com/docs/tws-api/doc/md/historical-bars),
[Alpha Vantage](https://www.alphavantage.co/documentation/),
[Finnhub](https://github.com/Finnhub-Stock-API/finnhub-ruby/blob/master/docs/DefaultApi.md), and
[Twelve Data](https://support.twelvedata.com/en/articles/5179064-are-the-prices-adjusted).
Synthetic fixture validation proves Meridian's mapping behavior; every live provider remains
**live-untested** until an authorized real-provider run establishes otherwise.

**Retention and migration.** Unknown basis is omitted from typed JSON, preserving legacy payload
shape and row digests. New known basis declarations participate in row and adjustment-plan identities.
No historical record is reclassified in place. Reacquire or independently verify old data before
using it in a raw-only workflow. Historical Parquet writes use `*_historicalbar_v2_YYYYMMDD.parquet`
with explicit basis columns, leaving v1 files unchanged; catalog discovery recognizes both generations.

Raw accounting marks, canonical replay, Designer replay and active corporate-action adjustment
require explicit Raw inputs. The daily accounting-source guard returns unavailable for a non-raw
latest observation. Dedicated raw accounting-close retrieval and its retained provenance remain a
separate capability; this contract does not add new raw requests or accept accounting treatment.
Research outputs preserve their basis, including rows whose adjustment factor happens to be one.
Replay rejects a change of historical basis within an effective symbol before consuming the mixed
bar; an Unknown-only generic research series remains distinct from raw-only accounting eligibility.
Projected primary and adjusted columns retain their own distinct basis companions. Derived price
features require a consistent known historical basis; a raw/adjusted transition cannot become an
investment return. Incompatible mixed export schemas fail explicitly instead of dropping bar fields.

### Acquisition completeness

A nonempty `GetDailyBarsAsync` result does not establish that the requested window was acquired
completely. An adapter that can tell (it admits or refuses rows, or knows sessions it could not
request) should also implement `IHistoricalAcquisitionEvidenceProvider.AcquireDailyBarsAsync` and
return a `HistoricalAcquisitionAttestation` for that call: completeness, rows received, admitted and
refused, refusal codes, dated gaps, and the retained receipt ID when it keeps evidence. Return the
evidence with the call; never derive it from mutable "last acquisition" state. Adapters without the
capability stay compatible and are classified `Unattested`. Source policies refuse attested-partial
acquisitions for backtest, valuation and redistribution use, and composite routing reports them as
`completed-partial`. See [declarative connectors](declarative-connectors.md#acquisition-completeness).

### Registration in CompositeHistoricalDataProvider

Do not assume that adding a service to DI makes the composite discover it. Add the compatible
historical descriptor and its typed factory, or use the established module-owned factory path;
verify the configured host actually supplies the intended provider to historical orchestration.
Test enabled, disabled, missing-credential, and fallback behavior at that composition boundary.

### Polygon option observation integrity

The Polygon options adapter reads reference contracts and chain snapshots with the existing secure
`PolygonPagination` helper. Reference pages request at most 1,000 rows, snapshot pages at most 250,
and each walk stops at 20 pages. Each buffered HTTP response is limited to 8 MiB. Continuations
must stay on the trusted HTTPS origin and exact requested endpoint path; credentials are replaced
with the configured key and normalized cursor identities detect loops. The dedicated named client
refuses HTTP redirects and disables automatic request logging because Polygon uses query-string
credentials. An injected test client must likewise not follow redirects.

A complete empty array is a legitimate empty result. Missing arrays, body-level errors, invalid JSON
(including duplicate keys), partial HTTP responses, invalid/looping cursors and page/size exhaustion
produce `OptionsDataUnavailableException`. `Outcome=Unavailable` means no usable population was
established; `Incomplete` means already-read pages/rows cannot establish the requested result.
Partial results are withheld. Existing options routing records unavailable evidence and tries its
next configured provider; caller cancellation always propagates. Single quotes use the documented
contract-overview endpoint, not the deprecated listing ticker filter.

Native identity comes from snapshot `details.ticker`. The adapter checks the native OCC date,
right and strike, requested expiration, reference identity, returned underlying, exercise style,
integer representable multiplier and equity/index classification. Reference and snapshot universes
must agree before strike filtering. Identical duplicates collapse; contradictory payloads or page
posture fail. Additional deliverables, adjusted numeric roots, binary/other payoffs, Bermudan style,
fractional/out-of-range multipliers and conflicting Security Master terms remain unsupported.
The adapter does not present Polygon as a listing exchange.

Optional current Security Master queries resolve Polygon/OCC identity, require consistent revisions,
validate current identity/term windows and bind the underlying before complementing missing terms.
Explicit equity, ETF and index classifications are supported. An omitted provider `type` does not
prove a vanilla payoff: it requires a complete governed Option definition with explicit
`isAdjusted=false`, or the read is unavailable. A CFI code can supply an explicitly classified style
or underlying; its standardization flag cannot prove a vanilla payoff. This intentionally leaves
older/incompletely classified references unavailable when no governed definition exists. These
current reads are not historical transaction-visibility evidence.

Quotes require an observed positive underlying price and actual bid/ask values and sizes, including
legitimate zeros. Optional volume, open interest, IV, greeks and last trade remain nullable. Session
`day.close` is not used as a last-trade price. Quote, trade, underlying and session-bar nanoseconds and
reported timeframes are retained independently from receipt time. Missing component times/feed
labels remain unknown; response-level `DELAYED` remains explicit even when a component says
`REAL-TIME`. A quote's timestamp comes from its source quote; a chain uses the oldest retained quote
and declares that the collection is not atomic. Future timestamps beyond five minutes of receipt
refuse as malformed; no prior-session observation is refreshed to retrieval time.

The chain selects its latest explicitly timed underlying observation and retains that observation
and its native source symbol even if strike filtering removes its option row. Conflicting prices
at the same underlying timestamp, or incomparable undated prices, fail rather than silently setting
ATM. The optional metadata survives source-generated JSON and existing operator API projections,
and feeds the existing provenance receipt. Nanoseconds serialize as strings to preserve exact
values for JavaScript consumers.

**Evidence:** deterministic fixtures are `synthetic-verified`; live Polygon compatibility is
`live-untested`. Tests cover multi-page acquisition, malformed/adjusted/missing terms, absent prices,
independent delayed feeds, cancellation, routing and retained JSON/API evidence. The existing
collector now keys contracts by exact strike, native root and economic terms (Batch M), and binds
cached chains to the requested strike range. The full chain retains native identity on every quote.

Primary wire-format references (checked 2026-12-09):
[option chain snapshots](https://massive.com/docs/rest/options/snapshots/option-chain-snapshot),
[contract references](https://massive.com/docs/rest/options/contracts/all-contracts), and
[contract overview](https://massive.com/docs/rest/options/contracts/contract-overview).


### Alpaca option observation integrity

Batch M uses the merged Polygon observation contracts and the shared `OptionContractValidation`
Security Master checks. Contract metadata is mandatory, not optional open-interest enrichment.
`/v2/options/contracts` explicitly requests deliverables and the expiration scope, follows bounded
20-page/10,000-row pagination, and validates native UUID, OCC root/date/right/strike, requested
underlying/expiration, style and multiplier. An alternate native root requires a complete governed
standard-option definition, as in the Polygon admission rule. `/v2/assets/{underlying}` independently verifies native
underlying UUID, symbol and class. Single quotes use the dedicated contract-by-symbol endpoint.
Expiration discovery is explicitly limited to the current UTC date through five years ahead;
it does not claim unbounded future listings. Exact-expiration requests use the supplied date.

Native `multiplier` and share-delivery `size` are separate. Admitted contracts require one verified
underlying-equity deliverable with amount equal to size and multiplier, 100% allocation, known T+0
through T+5 settlement and CCC settlement method. Native settlement evidence is retained without
adding settlement-processing capability. Non-100 positive integral multipliers are retained when
representable. Missing terms, adjusted numeric roots, mixed/cash/unknown deliverables, delayed or
undetermined settlement, fractional/oversized multipliers and contradictory governed terms refuse
explicitly. A delayed deliverable amount of zero or null is unresolved. Verified index classification
is refused as unsupported: this adapter cannot provide the required index spot observation or
index settlement semantics and never relabels it as an equity option.

Snapshots use ten pages of at most 1,000 rows, with 8 MiB buffered HTTP response limits. Every native
snapshot must join to validated metadata and the exhausted populations must agree before strike
filtering. Identical repeated payloads collapse; conflicting duplicates and reused native UUIDs,
malformed or partial pages, null rows, duplicate JSON properties, repeated/invalid cursors and
retrieval bounds refuse the result. Continuation tokens are encoded on fixed HTTPS endpoints;
credentials are request headers, redirects and request loggers are disabled. A credential-keyed
options budget charges every physical request (200/minute, 300ms spacing); 429 establishes a bounded
cooldown. It is shared across options instances, not a claim of quota sharing with all Alpaca
capabilities. There is no hidden retry or feed substitution. Cancellation remains cancellation.

`Alpaca.OptionsFeed` is explicitly `indicative` or `opra`; legacy null resolves to explicit indicative.
`Alpaca.OptionsUnderlyingFeed` independently chooses `iex`, `sip` or `delayed_sip`. OPRA entitlement
failure remains unavailable and never retries indicative. Successful explicit selection proves
request acceptance, not a separately verified subscription or OPRA agreement. Indicative quotes
are derived prices; indicative trades are derived and delayed 15 minutes. Feed identity remains
separate from source age: a stale OPRA observation never becomes indicative or newly observed.

Required bid/ask prices, sizes and quote/underlying timestamps must be present; observed zero stays
zero, and missing values never become zero or a last-trade substitute. Optional IV, Greeks, last
trade and open interest remain nullable. Alpaca's documented option snapshot has no session volume;
last-trade size and undocumented daily-bar fields cannot establish it. Source quote, trade and
underlying RFC3339 timestamps retain exact nanoseconds and original strings. Open interest keeps
its native date-only observation and metadata receipt time. Acquisition time never replaces them.
The chain is a non-atomic collection and DTE uses its acquisition date. `strikeRange=null` means all;
zero selects ATM, and a positive range selects that many listed strikes either side.

Valid exhausted empty metadata and snapshot populations return a successful empty result; failure
uses `OptionsDataUnavailableException` with unavailable/incomplete outcomes. Provider order and
fallback remain intact. `DistinguishesEmptyFromUnavailable` explicitly declares successful-empty
semantics for Alpaca, Polygon and synthetic options. Legacy adapters that can hide failure behind
null or empty lists keep the conservative false default; these answers remain unavailable and
cannot clear retained observations. The browser chain, expiration and strike routes distinguish failed coverage
from empty results; a failed refresh keeps the previous chain. Native contract identities, exact
strikes and request range survive collection; component source times, feed/entitlement labels and
receipt time remain inspectable in the browser. Put/call aggregates remain unknown if any
component is missing or reported open-interest dates disagree.
Confirmed-empty acquisition clears the prior matching-range chain from the browser and cache;
it does not erase a concurrent replacement. An unchanged BBO can still carry newer or newly
established source-dated underlying, trade or open-interest evidence. The quote cache accepts that
whole observation only when independent evidence improves without comparable regressions or conflicts; retrieval time alone
never establishes freshness.

**Evidence:** deterministic synthetic fixtures; live compatibility remains `live-untested`. The
supported contract profile is intentionally narrower than Alpaca's full product set. Current
Security Master checks are not historical visibility evidence; exhausted pages do not prove an
atomic market snapshot. No orders or external financial mutations are involved.

Primary schema references, checked December 10, 2026:
[contract listing](https://docs.alpaca.markets/us/reference/get-options-contracts),
[single contract](https://docs.alpaca.markets/us/reference/get-option-contract-symbol_or_id),
[option chain](https://docs.alpaca.markets/us/reference/optionchain),
[feed semantics](https://docs.alpaca.markets/us/docs/historical-option-data),
[November feed-default clarification](https://docs.alpaca.markets/us/changelog/2026-11-10-opra-feed-b3cd237),
[October deliverable-amount clarification](https://docs.alpaca.markets/us/changelog/2026-10-07-option-deliverable-amount-c94a723),
[index limitations](https://docs.alpaca.markets/us/docs/index-options).

### FRED point-in-time economic research (Batch N)

FRED observation dates, ALFRED real-time dates, acquisition time and actual publication
timestamps are different clocks. The new typed research lane does not manufacture bars or
publication timestamps. The older historical price interface remains a compatibility lane;
it is not admissible as point-in-time economic evidence.

Use `FredHistoricalDataProvider.GetEconomicDatasetAsync` with a
`FredEconomicDatasetRequest`. Modes:

| Mode | Acquisition |
| --- | --- |
| LatestAvailable | Explicit current UTC real-time date; comparison only |
| HistoricalAsOf | One completed historical real-time date |
| InitialRelease | FRED output type 4 through completed cutoff; comparison only |
| AllVintages | Output type 1 over available real-time history through completed cutoff |
| RevisionHistory | Output type 1 over explicit real-time start and completed cutoff |
| SelectedVintageDates | Independently acquired, complete output type 1 snapshots for each selected date |

Historical metadata is retained for each requested real-time window. A change in native
units, frequency or seasonal adjustment within a window is refused; split the window.
Only native levels (`units=lin`) and native frequency are admitted. FRED's transformed
and aggregated historical requests are not silently emulated. Bounds: 32 selected dates,
100 pages per window, 250,000 total rows and an 8-million-character raw response budget.
No partial dataset is returned after a failed page, incompatible metadata or conflicting revision.
Missing values are null; observed zero is a real value. Source response JSON is retained
with individual hashes. API credentials do not appear in receipts.

The scope-bound file receipt records actor, acquisition time, request identity, native
units, policy IDs, and exact response content. The immutable receipt SHA-256 is the
lookup and strategy-binding identity; there is no mutable series/latest alias or
fallback to an ordinary bar cache. The configured provider instance must attest its owned
tenant connection and credential generation before and after acquisition. Schema 2 receipts
retain opaque connection and runtime revision labels, not credentials. Schema 1 receipts
are inspection-only; reacquire with explicit history through an owned connection.
Existing legacy FRED bars are not migrated or promoted into this research lane.

Strategy Builder offers a scoped acquire/retain POST and scoped receipt GET:
`/api/workstation/strategy/builder/economic-datasets` and
`/api/workstation/strategy/builder/economic-datasets/{receiptSha256}`.
The response contains metadata and up to 100 preview revisions; raw source evidence
stays in the retained file. Example request:

```json
{"seriesId":"DFF","from":"2020-01-01","through":"2020-12-31","mode":"RevisionHistory","vintageStart":"2020-01-01","asOf":"2021-01-01","units":"lin"}
```

A saved composed strategy binds a named non-instrument series to a receipt digest,
exact native units and maximum age in calendar days:

```json
{"name":"macro","expression":"","economicInput":{"receiptSha256":"<64 lowercase hexadecimal characters>","nativeUnits":"Percent","maxObservationAgeDays":90}}
```

Expressions may consume `macro` after that series is defined; no economic observation
can create a tradable instrument. The daily research engine admits only information
already eligible at UTC session start under `fred-date-only-conservative-v1`: the
completed information date is the UTC decision time less 12 hours, then less one date.
A midnight UTC evaluation therefore admits at most the vintage two calendar days earlier.
Uncovered dates, conflicting revisions, explicit missing observations and stale inputs
remain unavailable. Latest-only and initial-release-only datasets cannot be used as
revised historical snapshots. The receipt is fixed in the strategy definition; reruns
read it from the same tenant/company scope and never substitute later values.
This does not fix look-ahead risks from other datasets, market session conventions or
strategy expressions. Do not use this research evidence for live promotion or as a
contractual fixing. FRED is an indicative distributor; the governed loan and observed
bond fixing write paths refuse FRED as a direct contractual publisher. Separately
reviewed bond economic intake still requires its explicit series-to-index binding and
source evidence; a missing vintage is not inferred from the requested date.

The browser offers acquire, preview, reopen and bind controls in Strategy Builder.
Desktop Backtest opens a native composed research editor: load and save scoped revisions,
edit the complete JSON schema, acquire/reopen and bind a receipt directly, validate, and execute
research backtests through the same server API. Review admitted values, warnings, journal,
equity and fills; the standalone Buy & Hold runner is unchanged.

Universe and signal scans require complete pinned economic admission evidence; incomplete
candidates are excluded from rankings and not described as quiet signals. Retained research
binds daily admission digests and immutable, scoped composed artifact identity into the
existing evidence service. Reproduction compares admitted-input digests as well as outcomes.
The research readiness review explicitly requires an approved execution adapter, and
promotion/live authorization refuse composed research artifacts. This is not a paper or
live deployment implementation. The additional discovery surfaces in #4058 and #4083
are separate unmerged changes; reconcile their common registration and API surfaces
before integrating them.

**Validation state:** implementation candidate; synthetic regression fixtures authored.
Live FRED/ALFRED response conformance, test execution, Windows/browser build and
generated registry regeneration must be confirmed before readiness or merge.

Official references: [series observations](https://fred.stlouisfed.org/docs/api/fred/series_observations.html),
[real-time periods](https://fred.stlouisfed.org/docs/api/fred/realtime_period.html),
[series metadata](https://fred.stlouisfed.org/docs/api/fred/series.html).

## 3. Symbol Search Providers (`ISymbolSearchProvider`)

Implement the search contract consumed by the shared search service. Keep exact identifiers,
provider attribution, asset/exchange filters, limit behavior, and unsupported filters explicit.
Identifier resolution through `ISymbolResolver` is a different contract and does not fill this slot.
Put provider-specific implementations in the provider-family folder, not `Core/`.

## 4. Unified DataSource Hierarchy (`IDataSource`)

The `IDataSource` / `IRealtimeDataSource` / `IHistoricalDataSource` hierarchy remains a separate
compatibility surface. Use `DataSourceRegistry` and `IProviderModule` only for the registration path
that actually consumes them. Do not label this hierarchy a universal replacement for shared adapter
contracts or infer that an attributed class has a production factory.

### `IProviderModule`

The catalog distinguishes descriptor-owned and module-owned factories. Its registration enumeration
withholds module-owned factories until successful module registration publishes them. FRED is an
existing example of this boundary. Preserve final configuration/credential checks even when a
module has been discovered; discovery alone must not bypass activation controls.

## 5. `IProviderMetadata` — Unified Provider Discovery

Keep declared capabilities aligned with compatible types, typed factories, and the data each
operation actually returns. Broad family instrument coverage does not imply identical streaming,
search, and options coverage. Add explicit exclusions for unsupported interfaces rather than
inventing placeholder implementations or promoting mapper-only assets.

The catalog checks type compatibility and requires a factory for advertised descriptor-owned
slots. A factory returning `null` means that capability is disabled by configuration or credentials;
it does not authorize substituting another provider family. Exercise these refusals in tests.

## 6. Credential Management

Follow [Provider Credential Operations](../operators/provider-credentials.md). Catalog-managed
providers use the encrypted store; a selected scoped record owns its complete credential set.
Missing fields must not be filled from another account's environment/configuration. Development/Test
or explicitly enabled migration fallback is separate and is disabled by default in packaged/customer
builds. Saving configuration or credentials does not itself activate a host runtime binding.

Do not copy the former universal Vault → File → Environment → Config precedence recipe into a new
adapter. Verify the host's actual credential context, connection ownership, account/environment,
and enabled state. Use synthetic credentials and deterministic failure fixtures for routine tests;
live credentials are a separate, explicitly authorized validation concern. Never commit secrets.

## 7. Channel Buffering (`EventPipelinePolicy`)

Use the [current policy](../../src/Meridian.Core/Pipeline/EventPipelinePolicy.cs), choosing behavior
according to loss tolerance rather than applying `HighThroughput` indiscriminately:

| Preset | Overflow behavior and intended boundary |
| --- | --- |
| `DurableStreaming` | `Wait`; persistence-critical streaming where producers must observe backpressure. |
| `HighThroughput`, `Default`, `MessageBuffer` | `DropOldest`; intentionally lossy queues, not proof of durable delivery. |
| `MaintenanceQueue`, `CompletionQueue` | `Wait`; work/completion notifications must not be silently discarded. |
| `Logging` | `DropOldest`; not a durable business-event journal. |

A `Wait` channel requires handling a failed `TryWrite` or using an appropriate cancellable asynchronous
write; never ignore the result. Do not block provider callbacks on synchronous waits. Test overload
and cancellation through the chosen publisher path. The
[event pipeline](../../src/Meridian.Application/Pipeline/EventPipeline.cs) explicitly separates
in-memory admission from WAL/sink durability; queued does not mean persisted.

## 8. Configuration

Extend the real configuration type, binding/validation path, and sample only where the new provider
needs them. An arbitrary environment variable or JSON property is not automatically consumed by
`ProviderFactory`. Inspect the analogous configured family and prove both accepted and rejected
settings. Keep secrets out of configuration samples and distinguish paper, live, and simulated modes.

## 9. Directory Structure

```text
src/Meridian.Infrastructure/Adapters/
  Core/                 # shared catalog, factories, historical/search abstractions
  Alpaca/               # family-specific adapters and supporting partial classes
  Fred/                 # includes the module-owned registration example
  <ProviderName>/       # add the new family's concrete implementation here
  Failover/             # composite orchestration, not a new vendor family
  Templates/            # scaffold assets, not runtime provider activation
```

Consult the capability matrix for the complete folder inventory. Do not recreate obsolete layered
adapter directories or assume a provider mentioned by an old design has an implemented adapter.

## 10. Testing Providers

Cover type/descriptor/factory parity, configured construction, disabled or incomplete credentials,
source and simulation identity, data normalization, boundary failures, and cancellation. Streaming
needs acknowledgment/reconnect/overload cases; historical paths need ordering, range, pagination,
and partial-response cases. Brokerage needs host-registration and operation-specific tests.

Keep corporate-action release status and acceptance evidence separate from data retrieval. A
review-only provider must not gain acceptance authority through consensus or command content.
Use the source and test links in the capability matrix to extend the relevant existing suites.
A fixture pass proves the tested synthetic behavior, not live connectivity or account entitlements.

## 11. Step-by-Step: Adding a New Provider

1. Identify the consuming contract and source-owned family scope; read the nearest source README.
2. Implement the adapter in its direct family folder with truthful metadata and provenance.
3. Add compatible catalog types and typed factories, or the established module-owned path.
4. Wire actual host/configuration/credential consumption and test refusal as well as success.
5. Extend focused regression tests and the source-owned adapter readiness registry; regenerate its
   output rather than editing the generated matrix. Update capability and operator guidance.
6. Run risk-appropriate checks through [Engineering](../engineering/README.md), record the tested
   revision and limitations, and leave merge or sensitive activation to the owner and repository rules.

## Performance Considerations

Measure the actual provider/publisher path before changing batching, allocations, compression, or
pacing. A faster lossy queue is not an improvement to a durability contract. Keep vendor/account
limits distinct from repository defaults and avoid unmeasured throughput claims.

## Common Mistakes to Avoid

Do not confuse a metadata flag with an implementation, a descriptor with an enabled instance,
a socket with an authenticated subscription, an empty result with complete coverage, or a test pass
with production acceptance. Do not replace a scoped credential failure with another account's secret.

## Related Documentation

- [Provider capability matrix](../reference/provider-capability-matrix.md)
- [Credential operations](../operators/provider-credentials.md)
- [Engineering and validation](../engineering/README.md)
- [AI provider guide](../ai/claude/CLAUDE.providers.md)
- [Storage durability guide](../ai/claude/CLAUDE.storage.md)
