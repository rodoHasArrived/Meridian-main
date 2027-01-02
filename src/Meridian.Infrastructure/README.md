---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-INFRASTRUCTURE
path: src/Meridian.Infrastructure
status: active
owner_lane: Data Confidence and Validation
last_reviewed: 2026-12-28
---

# src/Meridian.Infrastructure

Alpaca and Polygon stock adapters use protocol keepalives. Their active subscription counts
require provider acknowledgments. The [read-only stock check](../../docs/development/provider-implementation.md#check-a-stock-stream-without-trading)
separates feed access from timely publication. The public greetings were live-verified on
2026-12-28. Authenticated Meridian WebSockets remain live-untested.

Alpaca uses binary MessagePack for the explicitly selected OPRA stream, with bounded
decoding and contract quantities. Its JSON crypto stream keeps the location and fractional
base-asset quantities. See [asset-specific delivery](../../docs/development/provider-implementation.md#check-asset-specific-delivery)
for the limits of replay identity and entitlement evidence.

Yahoo Finance daily history distinguishes an explicitly empty chart from a vendor error,
an incomplete HTTP response or unusable quote evidence, so a composite can try the next source.
Its direct minute and hourly bars declare regular-session alignment for intraday backfill coverage.
Synthesized four-hour bars have unknown interval coverage.

`AlpacaOptionsChainProvider` joins complete native contract metadata with complete snapshot pages
and verifies identity, expiration, underlying, exercise style, multiplier and supported deliverables.
It reuses the shared governed option-contract validation and observation provenance introduced for
Polygon. Source quote, trade and underlying timestamps, open-interest reporting dates and retrieval
times remain separate. Missing optional values remain unknown; a missing required quote component
or underlying price is explicitly unavailable. Incomplete pages and conflicting duplicates cannot
publish a complete chain. Adjusted or otherwise unrepresentable contracts refuse explicitly.
Alpaca and Polygon declare `DistinguishesEmptyFromUnavailable`; their exhausted empty populations
can be distinguished from legacy adapters that collapse failed acquisition to null or empty lists.

`Alpaca:OptionsFeed` is sent on every options request; `indicative` (also the omitted/null compatibility
default) retains modified quote and delayed trade semantics, while `opra` requests the entitled OPRA
feed. `Alpaca:OptionsUnderlyingFeed` independently selects `iex`, `sip` or `delayed_sip`, defaulting
to `iex`. Provider-module `optionsFeed` and `optionsUnderlyingFeed` settings override these app
values. Authentication/entitlement refusal never selects a different feed. The named options HTTP
client disables redirects and request logging and does not retry below the adapter's physical
request budget. Provider evidence is synthetic-verified only after its deterministic tests run;
live compatibility remains live-untested. See [Alpaca option feeds](../../docs/reference/appsettings-schema.md#alpaca-option-observation-feeds).

The Alpaca option reader checks the [required stock trade fields](https://docs.alpaca.markets/us/reference/stocklatesttradesingle-1)
before it can price a quote or select strikes. It requires a positive size, trade ID, venue, tape,
price, timestamp and condition array. The endpoint can repeat an auction size in a price report.
Stock conditions `M`, `Q` and `9` make the underlying unavailable. The reader also refuses malformed
condition arrays, invalidated sales and prints ineligible for the latest price on the reported tape.
For example, `I` (odd lot) stays in trade history but cannot set the latest price. A `B` on tape C
denotes a bunched trade. On tapes A and B it denotes an average price. The reader accepts eligible
corrected sales and actual auction trades (`O` and `6`). Option conditions keep their separate meanings.

Alpaca account snapshots derive margin debit only from valid reported cash. Missing or malformed
cash leaves `MarginBalance` and `MarginLoan` unavailable and the snapshot incomplete; explicitly
reported zero cash still establishes zero debit. Offline WireMock scenarios exercise the real
gateway and retained-order recovery with synthetic accounts; these do not establish live certification.

Plaid balance parsing preserves absent currency as unavailable instead of supplying USD. The
workstation admission path requires current balance evidence and the retained account currency
before recording a cash snapshot; available funds are not substituted for current balances.

`PolygonOptionsChainProvider` traverses bounded reference and snapshot pages through
`PolygonPagination`, rejects malformed/incomplete populations, and validates nested native identity
against reference and optional current Security Master terms. Missing underlying price, payoff type,
exercise style, multiplier or classification never receives a contractual default. Source quote,
trade, underlying and session-bar timestamps/timeframes remain separate; exact nanoseconds survive
JSON. Adjusted deliverables and unsupported terms refuse explicitly. The named HTTP client refuses
redirects and suppresses query-bearing request logging. Evidence is synthetic-verified; live provider
compatibility remains live-untested. See [Polygon option observations](../../docs/development/provider-implementation.md#polygon-option-observation-integrity).

Historical adapters expose an optional `GetRawAccountingCloseAsync` capability whose default is
unavailable. Alpaca implements it with a separate `adjustment=raw` request while retaining its
configured research adjustment and existing HTTP/quota ownership. Complete pagination and valid
source rows are required. `AccountingClosePrice` retains raw basis, provider, feed, symbol, session,
price and the original record's SHA-256 in the accounting evidence reference. The adapter's focused
fixtures are synthetic; this capability remains live-untested.

`DataQualityMonitor` retains the date range and alert threshold with each cached symbol assessment.
`GetCachedInputEvidence` snapshots the assessment already known when an observation is captured;
it does not assess a historical fill later or claim that a symbol/range score is a per-row score.

Historical providers declare each complete OHLC set's `HistoricalPriceBasis`. Polygon/Finnhub/
Twelve Data return split-adjusted history, Yahoo exposes split-adjusted and fully adjusted sets,
Tiingo/Alpha Vantage expose raw and fully adjusted sets, and Alpaca follows its exact requested mode.
Unverified feeds and the synthetic model retain Unknown; field names and identical prices never
establish raw availability. Base wrappers, composite alias binding and queued backfill preserve the
basis. Polygon rejects contradictory response adjustment flags, while Nasdaq selects complete OHLC
sets atomically. Synthetic fixtures cover these declarations; live provider compatibility remains
live-untested. See the [basis contract and provider table](../../docs/development/provider-implementation.md#historical-price-bases).

IBKR daily and intraday trade bars and Twelve Data daily bars retain fractional quantities in
`ExactVolume`. IBKR also supplies `ExactAdjustedVolume` for its adjusted daily projection.
Use `TradedQuantity` for financial calculations. A reported zero is numeric. Missing
Twelve Data, Alpha Vantage daily and Yahoo Finance volume is `Unavailable`. Polygon
FX quote activity is `NotApplicable`. Both states have null trade quantity and no
trade notional. Negative trade volume remains invalid on IBKR trade requests.
The legacy whole-unit `Volume` field cannot establish availability by itself.
`HistoricalBar.Quantity` requires a known quantity and throws when it is absent.

Unmarked retained bars keep their numeric meaning. Availability is omitted for
ordinary numeric bars to preserve existing receipt hashes. Non-numeric historical
observations use the existing v3 Parquet event envelope, leaving typed v2 files
unchanged. Consumers of both versions must read the envelope before interpreting
volume. Rebuild clients for the nullable historical notional and chart totals,
decimal reconciliation and breadth volumes, and optional plot volume.

Cumulative VWAP and OBV stop at the first unavailable input. Price-only indicators
continue. Missing volume blocks liquidity screens and participation fills.
Twelve Data rejects values that would round during parsing. Simulated participation
limits apply before rounding down to executable whole shares.

Host backfill routing retains throttle and rotation counts by provider and UTC date beneath
`DataRoot/_meta`. It writes the last seven UTC dates atomically and keeps recent individual
observations in memory. Durable history records route observations independently of the shared
admission budget and its vendor reset policy.

NYSE direct data sources and unified streaming refuse activation in production, packaged and
customer builds until their provider-wide credential path supports retained tenant/account
ownership. Final host posture and direct-construction environment flags are checked before
credential configuration is read or a client is created. Development compatibility is retained;
this refusal is covered by synthetic fixtures and does not establish live-provider compatibility.
Protected hosts expose only a credential-free unavailable NYSE diagnostic source, so enumerating
provider quotas cannot activate NYSE or prevent diagnostics for other providers.

Historical adapter factories apply catalog-backed priorities and request caps when constructing the
provider and limiter. Twelve Data capabilities share weighted/daily limits and the stricter
physical-request spacing from the editor; changed limits require a host restart. OpenFIGI
uses the same catalog and retains a maximum 25/minute when credentials resolve dynamically.

Twelve Data daily history retrieves overlapping windows of at most 5,000 calendar days and
withholds the aggregate until all requested windows succeed. Body-level quota, entitlement and
upstream errors remain distinct from an unknown symbol or a valid empty date window. History
retains the shared credential request budget and the current historical HTTP retry owner.
These behaviors are synthetic-verified and live-untested.

`BaseSymbolSearchProvider.SearchAuthoritativeAsync` preserves HTTP, transport, credential and
throttling failures for explicit candidate review. Alpaca also rejects malformed responses and
missing asset identity or filter facts; those failures cannot become successful empty lookups.
Existing autocomplete keeps its best-effort behavior. Alpaca bond discovery uses the retained `fixed_income` filter; evidence is
synthetic-verified in tests and live-untested without a configured provider run.
Disposing a symbol-search provider cancels its queued quota waits and in-flight requests while
preserving the shared credential budget for replacement instances.
Authoritative decoding requires asset names because issuer matching depends on them, and refuses
partial HTTP responses and content ranges. Providers must
implement the strict decoder explicitly; its default refuses unsupported authoritative lookups.
Unknown raw asset classes cannot establish complete search evidence. The authoritative decoder
recognizes Alpaca's documented response classes independently of supported query filters, and maps
`treasury` and `corporate` responses to fixed-income candidates. Ordinary decoding stays tolerant.

Bond identifier discovery uses `OpenFigiClient.LookupBondIdentifierAsync`: ISIN/CUSIP lookups no
longer assume Equity, competing bond FIGIs remain unresolved candidates, and equity ticker
resolution keeps its existing scope. Broker snapshots retain accrued interest and valuation basis;
IB's average-cost placeholders are `CostDerived`, while Alpaca marks are `ProviderReported`.

FRED's `GetEconomicObservationsAsync` is a separate typed, vintage-bound path for explicitly
mapped rate/index series alongside the legacy synthetic-bar compatibility API. Fixed-income
ingestion preserves original decimal text, provider units, observation date, publication
(unknown when unavailable), vintage interval, retrieval time and transformation metadata.
Constant-maturity Treasury yields are labeled par-curve observations and are never silently treated
as zero rates or discount factors. Missing observations remain missing, malformed/truncated
populations refuse, and source evidence never includes credentials. Provider verification here is
synthetic; live FRED access remains untested.

Gap inventory preserves date-only records as calendar dates before attempting timestamp parsing.
Actual timestamp records still use their UTC date, regardless of the collector host's time zone.

Standalone HTTP resilience applies a fresh timeout to each attempt inside the total operation budget.
Historical requests keep bounded network attempts while quota and `Retry-After` waits remain
cancellable by the caller or provider disposal, without consuming an HTTP deadline.
Quota responses (HTTP 429) pass straight through to provider handling, retaining `Retry-After`
for the quota-aware backfill scheduler; they are neither generic retries nor circuit-breaker
failures. Caller cancellation is also excluded from circuit-breaker failures.

The queued backfill worker fetches and stores daily bars only. A request for any other granularity fails without fetching or writing, instead of storing daily bars under that granularity's file prefix where gap analysis counted them as coverage. `DataGapAnalyzer` reads `bar_15min` files as 15-minute data, not 5-minute.

`BackfillJobManager` applies request-progress updates and serializes the job under one lock, so parallel request workers cannot corrupt progress or fail a succeeded request. `GapsFilled` counts each filled date once.

The active backfill route shares per-vendor admission, cooldown, and health across direct and queued jobs.
The worker records a vendor attempt when it calls that adapter, retains provider attribution and fixed
fallback codes, and counts a session as filled after its canonical-symbol bars reach storage.

Alpaca streaming trade deduplication keys on trade id and venue as well as symbol, price, size and timestamp, so distinct prints with identical content are kept while a re-delivered message is still suppressed.

The backfill worker's connectivity handler is documented as logging only; offline-queued requests resume on the worker's next poll (at most `EmptyPollMaxDelay`).

`RateLimiter` serialises its expired-timestamp cleanup, so concurrent callers cannot dequeue a fresh timestamp and undercount the window.

Named clients retry only read-only HTTP methods. A request that can change state is sent once unless it
sets `SharedResiliencePolicies.RetryIsRepeatSafe`. Alpaca and Robinhood order submissions are never
repeated: a 5xx, 408 or 409 answer to a new order (and 422 from Alpaca) is raised as uncertain, while
other client errors, including 429, are rejections.

Historical HTTP requests use the base provider as their retry owner. Each send attempt acquires
capacity, including retries; the named-client retry policy yields to these requests. This includes
FRED's `GetRateObservationsAsync` series metadata and observation requests and
`GetEconomicObservationsAsync`, without changing their units, vintage handling or response parsing. The network
attempt timeout starts after quota acquisition, so waiting for pacing or a cooldown does not
consume the request's network timeout. Throttling
responses publish a cooldown even when returned to the caller, and `Retry-After` delays subsequent
attempts. Historical adapters record each HTTP 429 in the bounded quota history for their request.
Pinned and composite routes retain the original observation when an adapter translates it to a
typed failure. Composite routing also records the next provider as a distinct rotation. A host's
data root retains daily throttle and rotation totals across restarts. Vendor body-level quota
denials have no HTTP 429 status. This evidence is synthetic-verified and live-untested.
Corporate-action adapters read a currency through `ProviderCurrencyCodes`, which looks at the case
before folding it: `GBp` is pence and becomes `GBX`. A minor unit without an accepted code (`ZAr`,
`ILA`) withholds the record with `currency-unsupported`. No adapter converts an amount.
Brokerage adapters label the account, position or activity the same way and keep an unaccepted minor
unit as stated, so later checks refuse it. Plaid treats a minor unit as an unsupported currency.
A declarative connector's `semantics.currency` follows the same rule: `GBp` declares `GBX`, and a
definition that declares `ZAc` or `ILA` is refused with `unsupported-minor-unit`.

Twelve Data history, symbol search and corporate actions share the `api-requests` budget
for the same API credential; different credentials and vendor quota groups retain separate budgets.
Provider disposal does not discard a shared budget. Credential values are hashed in registry keys.
Twelve Data counts credits: history/search cost one per request, while each dividends and splits
request costs 20 per symbol. Its default Basic profile allows eight credits per minute and 800
per UTC day, and refuses fundamentals before HTTP until `FundamentalsEntitled` is explicitly set.
`ProviderQuotas:TwelveData` declares account limits separately from entitlement; `NoDailyLimit`
must be explicit for an uncapped paid account. Numeric capacity never grants paid access.
Alpha Vantage history/search/corporate actions share five requests per minute and a conservative
25-request rolling 24-hour cap by default; its published daily limit names no reset boundary.
`ProviderQuotas:AlphaVantage` can declare the actual account limits and `NoDailyLimit`.
Short and daily admission charge the full cost atomically; cancelled waits charge neither.
A backfill using reserved headroom releases its admission slot while waiting for capacity so other calls can use the reserve.
Pacing rounds positive waits up to milliseconds, including nonintegral paid-plan intervals.
Effective account profiles cannot differ across capabilities sharing a credential and quota group.
Registry state survives provider recreation/disposal within the process. It is not persisted across
process restart and cannot coordinate another Meridian process or requests from another application;
vendor responses remain authoritative. Other provider families retain their existing capability budgets.
These paths use synthetic regression tests; live provider compatibility remains live-untested.

Vendor references checked 2026-11-13: [Twelve Data credits](https://support.twelvedata.com/en/articles/5615854-credits),
[dividends](https://twelvedata.com/docs/fundamentals/dividends/),
[splits](https://twelvedata.com/docs/fundamentals/splits/), and
[Alpha Vantage support](https://www.alphavantage.co/support/).

IB historical requests ask for epoch-second bar times (`formatDate = 2`) and send UTC, culture-invariant end times; a zone-less TWS-local timestamp is refused rather than read as UTC. IB execution times (`yyyyMMdd-HH:mm:ss` UTC, or `yyyyMMdd HH:mm:ss <zone>` including legacy `US/*`
names) parse through `IBCanonicalPayloadMapper.TryParseExecutionTime`; a zone-less local time keeps the
receipt-time fallback. Fresh IB execution reports carry the broker `execId` as `ExecutionReport.ExecutionId`
and deliberately leave `LastFillQuantity` unset, so restart adoption stays off without durable
execution-ID deduplication. `IBDurableResultStore` publishes an update to memory only after the fsynced atomic file replace succeeds. `ProviderRegistry` availability probes rethrow caller cancellation.

IB streaming unsubscribes (`UnsubscribeMarketDepth`, `UnsubscribeTrades`, `UnsubscribeQuotes`) unregister
the ticker from `IBCallbackRouter` once TWS accepts the cancel, so late callbacks for a cancelled
request are dropped instead of writing into a book a resubscription has just reset. Reconnect replay
resets each depth book before re-sending its request, because TWS replays the full book from
position 0 and kept levels would otherwise be duplicated. When the connection is lost, the manager
unregisters every streaming ticker from the router and clears each subscribed depth book, so nothing
routes and no book sits frozen at its last levels during the outage; each (re)connect replay starts
from no registrations, so the router routes exactly the retained subscriptions it re-sends.

Statement importers retain parser revision and upstream executed mapping proof; pre-normalized imports without upstream proof remain non-comparable. Immutable match artifacts retain that mapping fingerprint. Source-generated import and match hashing supports exact completed-checkpoint verification without rewriting legacy bytes.

Broker amendment and cancellation failures retain the broker-observed order status and use
operation-specific reports. Alpaca amendments resolve explicit client/broker identifier namespaces
and retain replacement aliases. Successful PATCH responses remain provisional until independent
replacement evidence confirms the successor, and a linked successor confirms the amendment only when
its quantity and prices match the requested terms, and a requested trail only when the successor's
`trail_price`/`trail_percent` is known and equal (a trailing stop's derived `stop_price` is not compared);
otherwise it stays pending. A refused PATCH whose
re-read shows a replacement link is reconciled the same way instead of being reported as refused.
Robinhood's cancel-then-replace crosses two send boundaries: failures before the predecessor's cancel are
not sent, and failures after the confirmed cancel but before the replacement POST report the known outcome
(cancelled, no successor); outcomes after the cancel are always delivered. Reconnect FILL-activity reports carry the broker's `replaces` link so a
successor's fill stays bound to its original order after a restart. While a replacement is unconfirmed, cancellation also
cancels the candidate successor and stays pending until it is proven inactive. A candidate that executed before
that cancellation publishes its cumulative fills through the replacement chain first. Once a
replacement is confirmed, Alpaca refuses to cancel the `replaced` predecessor, so cancellation follows
the broker's `replaced_by` links to the live successor and stays pending, cancelling nothing, when a
link cannot be verified. A multi-leg package parent is returned with an empty symbol and side: REST
reconciliation and the trade-update client leave it unnormalized (its legs are separate orders) so it
cannot fail the durable inbox for other orders, and recovering or amending one is refused.
The Alpaca gateway identifies the account by its account number, the identifier operators see and
verification records; the internal UUID from the same response is accepted as an alias on requests,
answered under the name the caller used, declared as an alias on the catalog entry, and still
forms the gateway's durable scope identity (trade-update inbox and OMS recovery journal).
Alpaca corporate actions are read from all 16 documented Market Data `v1/corporate-actions`
families: cash/stock dividends, forward/reverse/unit splits, spin-offs, cash/stock/mixed mergers,
redemptions, name changes, worthless removals, rights distributions, partial calls, reorganizations
and capital-gains distributions. Multi-security allocations and separate capital-gain components
are retained in typed source payloads; types without an economic date explicitly identify their
process-date staging placeholder and missing economic date. Stock dividends
retain additional shares per held share; merger effective dates remain explicitly identified.
Recipient symbols are source terms awaiting mastered-security resolution, never invented IDs.
Native IDs plus family and canonical payload hashes identify observed revisions, and each staged
proposal retains the original JSON record and its exact UTF-8 digest. Mapping version v2 appends
new evidence-bearing revisions without rewriting historical proposals. Explicit currency is retained;
unknown currency stays unknown. A refused or partly failed fetch returns
nothing rather than a partial history. `FetchWithOutcomeAsync` reports that case as `Unavailable`
(no credentials, or the first page failed) or `Incomplete` (a later page failed, a page token
repeated, or the page limit was exceeded) so ingest can tell it from a provider with no actions;
Alpha Vantage, Finnhub, Nasdaq Data Link, Tiingo and Twelve Data also report explicit HTTP,
credential, decoding and record-level coverage outcomes. Legacy collection-only implementations
report unknown coverage, which cannot certify that no actions exist. Alpaca coverage lists all 16
requested and mapped endpoint families and the US/complete-data/process-date
query window. REST snapshots cannot establish cancellation history, complete amendment history or
announcement timeliness. Same-ID conflicting revisions within one traversal fail closed. The provider
is review-only: its records are staged for review and never applied automatically. Broker corporate-action
quantities preserve source signs, including removals and reversals without a trade side. Public-schema
examples, independent issuer/exchange facts and synthetic broker activities are covered by
[the corporate-action comparison tests](../../docs/testing/alpaca-corporate-action-coverage.md);
live provider and account compatibility remain live-untested. Alpaca historical quotes, trades and auctions always use the
symbol-keyed routes, accept numeric trade ids, treat a caller's limit as a bound on the result, and
send no feed for auctions, which exist only on SIP. Tick windows are sent as UTC instants, and an
auction range ends on the requested date, which Alpaca treats as inclusive. Order and
amendment recovery refuse evidence read across a connection change, rechecked before every report, and `accepted_for_bidding` is a valid provisional
snapshot state. Durable trade-update hashes omit derived metadata
while serialized pending reports retain it, preserving replay identities across upgrades.
Interactive Brokers implements order and amendment restart recovery from its authoritative
open-order snapshot, matched by orderRef: echoed terms select the amendment outcome, absent or
ambiguous orders stay unresolved, evidence read across a reconnect is refused, and recovered
orders can be cancelled but not amended. The gateway exposes `IBrokerageConnectionState`: its
scope is the trading environment plus the accounts IB reports via `managedAccounts` for the current
login. Recovery requires the exact external account retained from the order's broker acknowledgement,
or an explicitly host-pinned `recoveryAccountId` for legacy records. Membership in the login's managed
account set never substitutes for order ownership. Unknown ownership stays unresolved before lookup.
The bounded environment policy supports numeric `DU` paper and `U` live individual accounts, verified
from broker callbacks and checked against `UsePaperTrading`. Unknown/advisor prefixes, mixed environments,
and configured-environment contradictions leave the recovery scope unavailable. Multi-account recovery
requires retained or pinned exact-account evidence. Host/port configuration is not environment proof.
See [IB's paper-account identification](https://www.interactivebrokers.co.jp/en/support/customer-service.php?p=contact)
and [TradeStation Global's IB live/paper account guide](https://www.tradestation-international.com/global/simulated-trading/).
These references ground the narrow supported convention; other account classes require separate broker evidence.
Broker execution callbacks retain their explicit external account and cannot advance a different owned
account's cumulative cache. When `orderStatus` precedes `openOrder`, the later account observation enriches
the latest owned-session report without changing its lifecycle, cumulative fills or prices. Account
evidence reused by status/cancel/error reports is scoped to the callback session.
Its connection generation also advances when the client loses or automatically restores the
transport, and cancellation routes are installed only for evidence from the current session.
Recovery stays unresolved for a fill price that is not confirmed cumulative, for any amendment that
requested a trail (the snapshot carries no trailing term), and for an order whose contract is not a
reported stock. A route recovered from a snapshot is valid only in the session that read it; after a
session change it is dropped and refused until reconciliation recovers the order again. Cancel and
modify check the session and send under the same gate as every session change, so a session-scoped
order id is never sent into a later session, and stale-route cleanup removes only the exact stale
context it found. An open-orders request abandoned before its `openOrderEnd` (which carries no request
id) leaves that end owed, so it is drained rather than completing the next request early. Status
echoes that the open-order snapshot produces for orders this session does not track are kept as
recovery evidence rather than published as live reports. Interactive Brokers retains uncertain amendment context for late acknowledgements, sizes execution
fills against pending exposure, keeps cancellation available, and keys
positions by exact account ID plus qualified contract identity. The read-only account adapters
for IB, Alpaca and Robinhood mark missing broker amounts on the balance snapshot. Use the
nullable reported fields when comparing evidence. IB derives an account's environment only
from the verified managed-account set for the current session.

Alpaca freezes the upper bound of a past `since` query before reading the first page.
Unbounded reads and out-of-window postings do not attest coverage. Ordinary imports retain
late rows. Unresolved corrections or partial responses require review. Alpaca supplies
confirmed number and UUID aliases in raw account evidence for duplicate checks. Its API
selects by creation time and an activity date may describe settlement. The Robinhood
read-only bridge cannot verify bounded retrieval and ignores unsolicited window claims.

Robinhood replacement submits only after
confirmed cancellation with cumulative fill evidence, for the intended total less chain fills.
Unconfirmed Robinhood replacement attempts retain their reference and reconcile exact broker
history before further operations. Empty, incomplete, or ambiguous history remains unresolved;
confirmed candidates restore replacement-chain routing and cumulative fill economics. Robinhood
submits replacements under the OMS-persisted reference, and restart recovery reads each earlier
chain member's final fills so a predecessor fill the store never booked is attributed exactly.

Running Robinhood read-only account, portfolio, and activity synchronization reads the current
host-owned OAuth token for each request, including connection, rotation, and revocation. Polling
distinguishes lifetime cancellation from request timeouts and retains authentication, throttling,
and outage classifications for failed batches.

Robinhood `GetPositionsAsync` fails when options positions cannot be read rather than returning
equities alone, and still reads options when there are no equity positions. `GetAccountInfoAsync`
refuses an empty account list instead of reporting an "unknown" active account with zero balances.

Alpha Vantage adjusted OHLC uses the adjusted-close/raw-close ratio independently of the session's
split coefficient. Yahoo daily history includes boundary padding and uses historical exchange
timezone rules for session dates, falling back to the supplied offset and then UTC when absent.
Alpaca symbol search initializes authentication after credentials are assigned. Alpaca asset
search and option contract discovery are Trading API resources and follow the selected credential
record's paper or live Trading API host, then `ALPACA_TRADING_ENVIRONMENT`; with neither, a paper
key ID goes to paper and anything else stays on the live host, because a paper key pair is refused
there. Contract discovery states its expiration horizon and follows page tokens, and returns
nothing rather than a partial chain when a page cannot be read. Option chain snapshots and quotes
read the underlying's latest trade first, because the snapshot payload has no underlying price,
and join open interest from the contract listing. OpenFIGI resolution
learns canonical identities only from complete, unambiguous exchange and instrument evidence;
broad NASDAQ requests include UW, UQ, and UR while exact venue requests remain distinct;
discovery can still return candidate lists. These corrections support `W1-DATA-001` and `W7-LIVE-001`.

Local ETL post-processing requires the checksum, length and file timestamps captured while staging. Replacement deliveries at the same filename fail cleanup without being deleted or archived. Destructive cleanup atomically claims the original directory entry and verifies it again before acting; a conflicting new drop remains in place, and an interrupted claim is restored or retained for explicit recovery.

Robinhood read-only synchronization logs failed HTTP status codes without endpoint URLs or response
bodies, which can contain account identifiers or provider-returned private details.

Alpaca portfolio snapshots carry explicit completeness evidence. Missing cash, equity, buying
power, restrictions, or position fields cannot be certified as zero balances or an empty book.
The connection epoch revokes live risk evidence after credential/environment changes and stream
reconnects. Recovery queries the original client order identity, including terminal fills, and
never resubmits an order.

Persistence is supplied through `Core.IO.IAtomicFileWriter`, `Contracts.Etl.IEtlStagingStore`, and
ProviderSdk `IBackfillBarWriter`. Infrastructure has no project-reference path to Storage;
application/host composition supplies Storage implementations. See the PRD-108 inventory in
[`layer-boundaries.md`](../../docs/architecture/layer-boundaries.md).

Immutable statement match artifacts retain source-comparison completeness, represented population kinds,
and the executed matcher/tolerance-policy fingerprint. Legacy artifacts omit these fields and cannot
establish clearing. The optional fields preserve legacy artifact hashes when absent.

## Purpose

`Backfill.ValidationProfiles` holds each provider's calendar-day tolerance for daily-bar recency.
The composite resolves each candidate through the shared provider lookup. Workstation jobs load
the saved tolerance on start. At host startup, the factory captures the future-skew, stale-event,
and latency tolerances used by Alpaca, Polygon, and Robinhood. Changes to those live thresholds
take effect after restart. A null stale-event threshold or zero maximum latency disables that check.

`StreamingFailoverService.ApplyConfiguration` swaps edited rule thresholds and backup lists (limited
to providers with a live client) and the health-check interval without a restart, keeping each
rule's active provider; new rules and removal of a rule a runtime drives are reported as deferred.
`SetProviderEnabled` excludes a provider from failover selection and recovery, and
`MoveOffDisabledProviderAsync` hands a rule off a disabled active provider through the normal
two-phase transition. `CrossProviderValidator` (backfill cross-validation, still off by default)
uses the configured tolerance policy's bar count and close tolerance.

Composite provider rotation retains the latest 1,024 quota observations across providers in
process memory. The existing rate-limit history API exposes observed throttles and the next
provider actually attempted, with known HTTP 429 status, request usage and reset time.
Restart clears this bounded history; it is diagnostic evidence rather than a durable audit.
Adjusted-history requests run the same provider-specific recency check and fail closed when
adjusted coverage is unavailable. They do not substitute raw bars; a chain containing real
providers cannot conceal unavailable adjusted coverage with synthetic prices.

Infrastructure contains provider adapters, HTTP integration, ETL adapters, resilience helpers, and concrete data-source implementations.

The Plaid HTTP balance adapter verifies expected Item identity for workstation sync. It preserves
the provider's account type and separate current and available amounts, and leaves missing or
unsupported currencies unresolved. [Plaid operations](../../docs/operators/plaid-provider-operations.md)

## Layer responsibility

This layer owns external integration details while depending on lower contracts and provider abstractions. It must not depend on application orchestration.

## Key folders and files

- `Adapters/` - provider and data-source adapters.
- `Http/` and `Resilience/` - transport and retry support.
- `Etl/` and `DataSources/` - import/export and source-specific plumbing, including the concrete
  SFTP publisher adapter for the Contracts-owned ETL publisher port.

## Important workflows

The New York Fed adapter reads SOFR Index levels separately from percentage fixings.
`GetSofrIndexLevelsAsync` returns the published level with its observation and retrieval dates.
The [margin comparison](../../docs/operators/brokerage-account-sync.md#compare-one-margin-charge-with-sofr)
requires the two exact boundary dates. Keep the index outside the rate-fixing catalog.
For a Canadian dollar overnight rate, see the separate
[Bank of Canada definition](../../docs/development/declarative-connectors.md#bank-of-canada-corra).


The Alpaca equity handoff verifies each trade symbol against both automatic correction and
cancellation lists on the current connection. A trade subscription alone can keep the normal
transport connected without qualifying the client for a verified failover.

`PolygonHistoricalDataProvider.GetEquityMarketStatusAsync` retains the overall market state,
optional overnight flag, server time, trading date and response digest. A missing overnight flag
stays unknown. The endpoint grants no trading permissions.

`PolygonOptionsChainProvider.GetBinaryResearchContractAsync` is a read-only listing lookup for
binary and KPI terms. A hypothetical payout requires matching settlement evidence. These
observations remain outside the standard contract resolver and execution paths.

[Massive's contract reference](https://massive.com/docs/rest/options/contracts/contract-overview)
defines the quoted KPI as the company's signed figure divided by the listing's integer scale.
Supply `BinarySettlementEvidence.ReportedValue` in the original units. For example, signed
earnings of −$1.36 per share and a scale of −1 correspond to a loss of $1.36 per share.
A hypothetical call struck at a $1.25 loss would pay $1. The reader accepts a nonzero scale from
−10¹² through 10¹². A tie remains unresolved.

When starting from a [Cboe settlement value](https://www.cboe.com/markets/us/options/market-statistics/product-data/kpi-settlement-values/)
already in quoted units, verify the underlying, metric, reporting period and units. Multiply
by the signed scale once to recover the original figure. For revenue quoted in billions,
115.844 at a scale of 1,000,000,000 corresponds to 115,844,000,000 dollars. Retain the
settlement document hash and the time it became available.

Alpaca and Polygon equity adapters isolate financial messages from subscription control traffic.
The failover client requires acknowledgment of the complete requested set and gates candidate
publication until handoff. Polygon uses retained exchange evidence, the Massive trading date,
separate execution and reporting clocks, decimal share fields and side-specific BBO venues.
See [streaming integrity](../../docs/development/provider-implementation.md#streaming-equity-observations)
for channel settings, offline evidence and known limits.

### Alpaca execution workflow evidence

Alpaca maps explicit equity session intent to `extended_hours`, exposes broker `last_equity` as nullable prior-close evidence, and supplies activity completeness cursors only after successful pagination. Canonical activity metadata distinguishes day precision from an exact transaction time. Existing execution envelope hashes remain unchanged. See [execution workflows](../../docs/engineering/execution-workflows.md) for reconciliation and the separately enabled paper probe.

Historical Alpaca, Polygon Security Master ingest, and Robinhood option-contract pagination
reject repeated continuation cursors. Failed Polygon ingest and Robinhood contract pages propagate
failure rather than publishing partial data as a complete response. Continuation URLs are validated
against the provider's HTTPS origin before credentials or rate-limit admission; Robinhood requests
are paced and dispose their responses. Registry updates apply new provider limits to the existing
limiter while retaining its current request history.

Provider construction preserves the credential resolver's selected record, including missing,
removed and deleted fields. Stored records cannot be overlaid by module settings; selected module
sidecars cannot borrow missing fields from environment mappings. Alpaca historical, streaming,
search, options, corporate-action and brokerage factories retain this ownership. Brokerage REST
and trade-update reconnects share the resolved credential snapshot and its retained environment.
Corporate-action adapters receive the resolved context explicitly, while legacy direct construction
still supports environment lookup. `ProviderFactoryCredentialIsolationTests` exercises actual
adapter construction and outbound request credentials across rotation, deletion and owner scopes.

Hosted OpenFIGI resolution/search and Polygon corporate-action requests resolve the selected
credential owner for outbound requests. Rotation takes effect on the next request; a deleted or
incomplete selected record cannot borrow a key from configuration, environment or another owner.

Tracked HTTP clients resolve circuit-breaker callbacks through their owning service provider.
Each named breaker is a provider-local singleton, retaining state across requests and handler
renewal while keeping independent hosts isolated. Composition regression coverage is in
`HttpClientFeatureRegistrationTests`; this supports `W1-DATA-001` provider-health reporting.

Streaming readiness requires acknowledged authentication and successful subscription replay on both
initial connection and recovery. Alpaca validates the provider's full subscription acknowledgment
before confirming replay or live subscription changes; rejected or timed-out changes invalidate
readiness. Transient provider control errors remain retryable instead of becoming credential failures.
Acknowledgments allow Alpaca's automatic correction and cancel/error channels only for requested
trade symbols. Invalid syntax, symbol-limit, and unsupported-channel errors remain non-retryable
configuration failures, so a permanent rejection stops the reconnect. Other failures are retried at the
capped delay until the feed is back; see
[Streaming Lifecycle Diagnostics](../../docs/architecture/provider-management.md#streaming-lifecycle-diagnostics).
Alpaca reconciles subscriptions against the current transport,
sends explicit unsubscribe frames after the last local reference is removed, and replays only
remaining subscriptions. WebSocket application messages, heartbeats, and close frames share a
per-connection send gate; canceled queued writes cannot move to a replacement connection.

Polygon daily/intraday history and corporate actions follow every continuation page with per-request
pacing and overlapping-record deduplication. Repeated cursors, invalid response envelopes, and failed
continuation requests fail the fetch rather than certifying partial coverage. The hosted corporate-action
fetcher reports endpoint completion and acknowledged persistence counts on success, typed HTTP/authentication/
throttling/persistence failures, and caller cancellation. An interrupted fetch retains completed writes.
Composite history preserves unavailable-provider evidence when candidates are backed off or throttled;
only successfully queried empty coverage can produce a no-data result, with bounded throttling retries.

Polygon streaming rejects missing, malformed, nonpositive, and out-of-range source timestamps, then
applies shared trade, quote, and aggregate quality validation. Source time remains distinct from
receipt metadata on published events; receipt time never substitutes for missing source evidence.

Canonical statement imports stream JSON to an exclusive temporary file, force its contents to
disk, then acquire a persistent per-import exclusive file lock before checking existence, publishing
with a no-overwrite rename, and completing the host-supplied `IAtomicFileWriter` directory-sync
policy. The lock file stays in place so later writers reuse the same inode; process termination
releases its open-handle claim. Caller
cancellation is checked before publication and is not observed after the rename commits.
Subprocess tests cover interrupted serialization, restart after acknowledged publication,
termination while holding the publication claim during directory sync, and concurrent writers
claiming one complete import. These are process-crash tests; they do
not certify physical power-loss behavior on every filesystem or storage device.

Backfill request admission captures the current activity context; queued worker execution restores
that parent explicitly rather than inheriting the worker's ambient context. Provider fetch and bar
storage spans are children of the backfill attempt and retain error/exception evidence on failures,
including internal timeout cancellations while the worker token is still active. Expected worker
cancellation leaves those spans without error status.
The request-only context preserves flags and trace state for in-process retries; it is not serialized
with jobs, so recovery after restart captures a new admission context or starts a new root trace.
The adapter-local `Meridian` activity source is subscribed by the common host-owned tracing provider
without an Infrastructure-to-Application dependency. See
[Distributed Tracing Operations](../../docs/operators/distributed-tracing.md).

Alpaca Trading API portfolio snapshots explicitly bind `us_equity` and `us_option` position
values to USD only when the authenticated account response explicitly supplies USD. The
[provider Trading API models](https://alpaca.markets/sdks/python/api_reference/trading/models.html)
define the account and position dollar-value contract. Unknown assets, crypto quote denominations,
non-USD accounts, and missing account currency remain unbound; statement intake rejects those
missing position currencies rather than inferring them from account base currency.
The [Trading Account](https://docs.alpaca.markets/us/docs/account-plans) currency can establish USD
for [trade fills](https://docs.alpaca.markets/us/v1.4.2/docs/account-activities), whose payload omits
currency. The gateway binds only Trade/TradeFill events to the already verified account's explicit
USD and records `currencySource=VerifiedAccount`, including activity-only bounded fetches.
Explicit activity currencies remain unchanged. Missing account currency and missing or blank
non-fill currencies stay missing; cash, dividends, fees, corrections, and busts never receive this
fill-specific binding. Direct canonical CSV intake validates currency against Core's shared
recognized-code catalog before retaining an import.

Alpaca statement activity synchronization validates source numeric strings before constructing
typed snapshots. Malformed supplied quantity, price, cash, or commission values fail the fetch;
fills require quantity and price, and cash activity requires a net amount. Portfolio completeness
uses the same decimal grammar as conversion, so unsupported notation cannot validate and then
become zero. Statement intake refuses snapshots carrying completeness diagnostics.

Canonical CSV import requires the currency column in the header and at least one data row.
Header-only statements cannot validate or persist as empty imports; every admitted row retains
explicit currency and invariant decimal evidence.

Canonical CSV statement imports require an explicit currency recognized by `CurrencyCodeCatalog`
on every row; unknown three-letter codes such as `ZZZ` are refused before persistence.
Older seven-column files must be regenerated with source-backed currency evidence; the
importer does not supply USD. Quantity, price, cash and nonblank fees use invariant decimal
notation without grouping separators. Missing optional fees remain absent, while malformed
fees fail validation and import before persistence. Quoted fields and explicit zero amounts
remain supported.

Use this module for provider implementation, external service integration, and adapter behavior.

The [adapter readiness registry](../../docs/source/data/adapter-readiness.yml) owns the source-level
inventory of every direct adapter family. Its [generated readiness matrix](../../docs/source/generated/adapter-readiness-matrix.md)
records capability claims, credentials and SDK dependencies, risks, degradation behavior, registration,
targeted evidence, ownership, and next actions. Readiness describes the implementation and its linked
evidence; live-provider validation and operator sign-off remain governed by the
[provider validation matrix](../../docs/reference/provider-validation-matrix.md).

`ProviderCapabilityDescriptorCatalog` inventories built-in adapter types and factory ownership for streaming,
historical backfill, symbol search, corporate actions, options, and brokerage. `ProviderFactory`
and `AddProviderServices` consume those same descriptors; the merged catalog derives its six
factory flags from them without constructing disabled adapters. Module discovery runs before
`BuildServiceProvider` and excludes descriptor-owned families, so a discovered Alpaca module
cannot replace configured built-in factories. Explicit plugin assemblies retain ownership of
their module-registered concrete factories and lifetimes. Every built-in capability slot must
declare a factory; metadata-only descriptors explicitly designate module ownership instead of
falling back to reflection-based construction. Composition consumes the SDK's successful module
capability registrations, so attribute metadata and unrelated DI registrations cannot bypass
module configuration or failed registration. External discovery metadata projects module-only corporate-action and
brokerage families into inventory without constructing them, including when disabled or awaiting
configuration. Synthetic, Polygon and NYSE compatibility data sources are also recorded.
`FredProviderModule` owns FRED historical and series-search registration, construction, and
capability declarations through the existing `IProviderModule` mechanism. Historical backfill
retains its explicit opt-in; search retains its credential-based default. Family disable settings
and configured/stored/environment credential precedence apply before construction. The module's
authoritative retained credential context wins over module sidecars and environment mappings,
including an empty selected record; credential read failures never activate a fallback key. Its
late configuration gate uses the final host credential resolver without contacting FRED; absent
credentials leave runtime capabilities unavailable while inventory remains visible. Hosted
resolution reuses container-owned singletons. Standalone `ProviderFactory` compatibility calls
delegate to module-owned factories, while hosted composition cannot recreate a failed or skipped
module through that compatibility path. Runtime registration retains the enabled contract set
for multi-capability adapters and isolates construction failures from other providers.
Options enumeration reuses successfully constructed module entries rather than retrying failed
factories during catalog reads.
`FredProviderModuleCompositionTests` and `ProviderModuleCompositionTests` cover these seams.
`YahooFinanceProviderModule` owns Yahoo's historical registration, construction, and descriptor
through the same module mechanism. Yahoo remains enabled without backfill configuration and
requires no credentials; either the family switch or `Backfill.Providers.Yahoo.Enabled=false`
keeps it unavailable. Its late availability check reads the final host configuration without
network requests. Hosted consumers share the container-owned historical singleton, including its
intraday aggregate interface, while standalone `ProviderFactory` calls delegate to the same local
factory. The adapter's existing priority, rate limits, coverage, and HTTP behavior are retained.
`YahooFinanceProviderModuleCompositionTests` covers default and disabled configurations,
final host configuration, lifetime ownership, catalog inventory, and standalone compatibility.
OpenFIGI's `ISymbolResolver` remains in the adapter inventory, while the operator matrix
projects only its six supported surfaces and omits resolver-only rows. Streaming instrument coverage is independently
declared, so Polygon's Forex/Crypto/Index historical coverage does not advertise unsupported
streams and synthetic option-chain coverage does not imply option streaming. Explicit exclusions
also distinguish hosted ingestion, mapper-only, template-only and orchestration families.
Catalog tests compare an explicit provider/capability inventory, enumerate adapter folders,
audit implemented shared contracts by reflection, and require reasons for excluded families.
Polygon's corporate-action fetcher, EDGAR reference-data ingestion, and NYSE compatibility
history retain their explicit exclusions from unsupported shared contracts. `ProviderCompositionTests`, `ProviderCatalogCompositionTests`, and
`ProviderModuleCompositionTests` exercise application features or the public registration method,
configured aliases, every declared capability, module factory precedence, and template/mapper
exclusions. Tests load every accepted family alias from serialized configuration, including
disabled families, and verify all six contracts through the actual application registration path.
The registry keeps streaming in the same family/contract factory store as other capabilities;
both streaming entry points share replacement and disable behavior. If streaming and search use
the same implementation type, concrete DI resolution reuses the search singleton while streaming
factory calls create independent clients. Catalog presence alone does not establish live-provider readiness, and merged granular
product metadata retains feed, entitlement, pacing, source timestamp, and quality declarations.
Search instrument coverage is also independent of options coverage. The NYSE registration helper
can bind configuration from the final host service provider; its compatibility interfaces resolve
the same source instance, and streaming uses those bound authentication options.

The legacy IB Flex broker importer streams XML and materializes only supported trade, position,
and cash rows. Its existing 32 MiB source-byte and 100,000-row ceilings are joined by independent
64-level nesting, 500,000 parse-node (including attributes), 50,000 per-row node, and 64 KiB scalar
limits, enforced while reading rather than after building a full document. Unrelated Flex sections
are scanned under those quotas but not retained in a parse tree. DTDs remain prohibited; nested
statements and element/text-based row payloads are rejected.

Validation and import share the same field rules. Account identity must come from the row or
statement; currency must be explicitly supplied as a three-letter code; required numeric fields
must contain invariant decimals without grouping separators. Missing values no longer become USD
or zero. Explicit zero values and source-provided statement account/date fallbacks remain valid.
Row checksums keep their existing uppercase SHA-256 identities, including retained row comments;
source/canonical artifact hashes and atomic import uniqueness remain owned by the existing snapshot
and canonical-store path. Cancellation propagates during XML reading and canonical row mapping.

Backfill worker shutdown closes intake, cancels and observes every admitted provider attempt,
atomically releases queue ownership, and retains a restart-safe job transition before owned
providers and queue resources are disposed. Its bounded completion reader remains live until every
admitted producer has quiesced, then drains every retained notification without loss before
shutdown completes; cleanup failures remain part of the terminal stop result.

Streaming failover is driven by the active transport. The composite client forwards the current
connection's diagnostics to the failover monitor: a connected transport is a heartbeat, so a quiet
but connected feed stays healthy, and a terminal state (`Failed`, or an unrequested `Disconnected`)
requests an immediate hand-off to the first viable backup. `Degraded` and `Reconnecting` are not
terminal, callbacks from a provider that is no longer the current connection are dropped, and a
standby provider's silence does not consume its failure budget.

Streaming failover uses a two-phase runtime handoff. The coordinator proposes a transition, the
client connects and restores the required subscriptions, and only then does the coordinator commit
the active provider; rejected or cancelled handoffs retain the prior provider and state.
Transitions fail closed when no live runtime handler is registered, and caller cancellation remains
attached while connection failure retries advance through candidate providers. Subscription changes
are reconciled with an in-progress handoff, and disposal rejects pending transition tickets before
disposing each provider instance exactly once.

Broker statement adapters capture bounded raw and canonical artifacts, compute authoritative hashes,
and parse those same immutable bytes. Interactive Brokers durable callbacks require tenant/company
ownership captured before transport; persisted keys include tenant, company, provider connection,
request correlation, and request ID, while unscoped legacy rows fail closed.

Every `IMarketDataClient` now inherits the ProviderSdk-owned
`IProviderConnectionDiagnosticsSource` contract. Adapters without a lifecycle supervisor receive a
conservative compatibility snapshot that never claims a live connection; supervised adapters must
override it with runtime evidence. `WebSocketProviderBase` supplies shared WebSocket state,
heartbeat, reconnect, and safe failure diagnostics; Robinhood supplies the same normalized shape
from `PollingProviderBase`; NYSE and Interactive Brokers retain subscription-health and
transport-specific lifecycle evidence. For polling, raw-socket, simulation, and fallback
diagnostics, `WebSocketState` is `None`. Consumers should use this contract instead of reaching
into provider-specific transport internals.

Alpaca streaming keeps equities, options, crypto, and news as explicit adapters with their own
WebSocket endpoints. Consumers resolve them through the capability-aware Alpaca asset-stream router, which
fails closed when a requested stream has no usable entitlement rather than falling back to equities. Its diagnostics carry a per-stream selected feed and entitlement (for
example, IEX versus SIP and indicative versus OPRA), so a connected price socket cannot be
misrepresented as consolidated or OPRA-entitled data.

Alpaca reference-data search preserves broker-supplied marginability, shortability,
easy-to-borrow, fractionability, and minimum/increment constraints on symbol details. Unfiltered
searches default to equities to keep the non-paginated asset response bounded; callers can
explicitly select crypto, options, or fixed-income assets when the configured Alpaca API
entitlement exposes them.

The public diagnostics interface, lifecycle/failure enums, and snapshot record retain their
existing namespaces but are owned by ProviderSdk so plugin contracts do not depend on concrete
Infrastructure. Infrastructure publishes type forwarders for adapters compiled against the former
assembly location.

Provider registry paths use the ProviderSdk-owned `ProviderIdentity` alias map before lookup,
capability reporting, and health aggregation. `ib` and `interactive-brokers` resolve to `ibkr`;
`nasdaqdatalink` resolves to `nasdaq`. The registry can hold all six contracts for one canonical
family and resolves each through its declared factory. Streaming factories create independent
clients. `ib-sim` transport and `ib-flex` credential resources keep their separate identities.
Family disable settings apply across capabilities; inventory does not grant a production factory
to template-only or mapper-only families.
`IHistoricalDataProvider.CoverageFeed` names the dataset an instance serves beyond its provider name
(Alpaca: feed and adjustment; `default` otherwise). Backfill resume treats dates as covered only for
the same provider and `CoverageFeed`.

Composite historical failover treats provider rate limits as structured signals only:
`RateLimitException` (including wrapped instances) or `HttpRequestException.StatusCode` equal to
HTTP 429. Adapter implementations should map vendor 429 responses at the HTTP boundary instead of
relying on exception message text such as "rate limit" or "too many requests".

Brokerage adapter mappers preserve explicit provider fill realized P&L when a venue payload
supplies it, while adapters without a native realized-P&L field leave the SDK value null so
accounting reconciliation can distinguish source evidence from inferred values.
Read-only normalized brokerage adapters can also pass through provider corporate-action and factor
events in activity snapshots, allowing downstream reconciliation to retain split, dividend,
amortization, paydown, and factor evidence without storing provider credentials or rebuilding
vendor-specific payloads in the workstation layer.
Provider corporate-action backfill adapters, including Polygon retained actions, Alpha Vantage
adjusted-daily dividend/split extraction, Nasdaq Data Link dataset dividend/split extraction,
Finnhub dividend/split endpoint extraction, Tiingo adjusted-EOD dividend/split extraction, and
Twelve Data paid-plan fundamentals dividend/split extraction, append retained actions through the Contracts-owned
`ISecurityMasterCorporateActionCommandService` seam so Infrastructure keeps vendor
transport concerns here while Application owns validation, append ordering, and structured audit
metadata.
Alpha Vantage symbol search is implemented as an opt-in `ISymbolSearchProvider` over the
credential-gated `SYMBOL_SEARCH` endpoint so its constrained free-tier quota is not consumed unless
the Alpha Vantage backfill family is explicitly enabled.
Twelve Data symbol search is implemented as a credential-gated `ISymbolSearchProvider` over the
`/symbol_search` discovery endpoint. It reuses `TWELVEDATA_API_KEY`, keeps Twelve Data's
8-request/minute free-tier pacing, and applies asset/exchange filtering client-side.
Tiingo symbol search is implemented as a credential-gated `ISymbolSearchProvider` over the
`/tiingo/utilities/search` endpoint. It reuses `TIINGO_API_TOKEN`, keeps Tiingo's
50-request/hour pacing, skips malformed or inactive rows, and applies asset/exchange filtering
client-side.
FRED symbol search is implemented as a credential-gated `ISymbolSearchProvider` over the official
`series/search` endpoint. It reuses `FRED_API_KEY`, keeps FRED's 120-request/minute pacing, maps
economic series IDs as reference-discovery results, and applies asset/exchange filtering
client-side.
Nasdaq Data Link symbol search is implemented as a credential-gated `ISymbolSearchProvider` over
the dataset-search endpoint. It reuses `NASDAQ_DATA_LINK_API_KEY`, returns exact
`DATABASE/DATASET` codes to avoid dataset/ticker ambiguity, supports database-code filtering, and
keeps the conservative 50-request/day pacing already used by the Nasdaq Data Link backfill family.
The shared symbol-search base class rejects non-positive result limits before the rate limiter and
HTTP path so direct secondary-provider calls cannot spend free-tier quota on invalid requests.
OpenFIGI symbol/reference-data enrichment prefers exchange-scoped mapping candidates when callers
provide an exchange hint, while preserving upstream ordering as the fallback when no exchange can be
normalized.
The Plaid adapter family owns only vendor transport and file-backed connection persistence:
link-token, public-token exchange, balances, transaction sync, investments, identity, webhooks,
and sandbox-transfer calls are mapped into contract DTOs before shared workstation services attach
them to fund-account, treasury, reconciliation, or evidence workflows.
QuickBooks Online accounting-system transport moved to `src/Meridian.DataIntegration` so provider
ingestion and source-evidence mapping live in the physical Data Integration design module.
Credential and connectivity checks in this layer must stay secret-safe and read-only by default:
provider credential responses expose masked status only, file-backed vault payloads must not echo
submitted secrets, and read-only brokerage sync adapters may fetch account, portfolio, activity,
corporate-action, and factor evidence without placing orders. Adapter readiness notes should link
any write-capable live execution path back to the shared execution governance gates.
Interactive Brokers contract construction resolves default SecType values from the Contracts-owned
`InstrumentTypeDescriptorCatalog`, while still honoring explicit provider SecType overrides such
as `GOVT` for government bonds. The IBKR gateway exposes its actual execution mode to the shared
OMS, so guidance or smoke builds are simulation-only and cannot be promoted into live routing by
configuration. It also owns account catalog, portfolio snapshot, and connected-session execution
sync: source-identified TWS execution callbacks provide fills and open-order evidence, while
account-scoped Flex imports remain the controlled reconciliation backstop for fees, cash,
dividends, interest, FX conversions, corporate actions, and prior-session activity.
TWS account summaries and positions remain keyed by provider account, including identical symbols
held in multiple accounts; an unknown requested account fails closed instead of inheriting another
account's balances or positions. Account-summary request correlation is registered before dispatch
so synchronous vendor callbacks cannot arrive before the awaiting operation exists.
Alpaca trade-update streaming accumulates complete WebSocket messages across fragmented frames,
bounds each message before UTF-8 decoding, and reconnects after an incomplete oversized payload.
The file-backed trade-update cursor store takes its cross-process lease through
`Core.IO.ExclusiveFileLock`: only sharing/lock contention is retried, with jittered backoff, and any
other I/O fault surfaces immediately instead of after the lease timeout.
Alpaca order cancellation accepts a typed client-ID or broker-ID namespace. Client identifiers use
only the provider's dedicated lookup route, so a UUID-shaped client ID cannot collide with an
unrelated broker UUID; DELETE receives only the resolved broker ID. HTTP 204 is acceptance rather
than completion: the adapter rereads that exact broker order and emits `Cancelled` only after the
provider reports cancellation or absence. If it filled in the race, the verified cumulative
quantity and average price are emitted as a fill. Open-order reads request nested pages at the
provider maximum of 500 and advance by broker-order cursor until a short page, so bracket children
and orders beyond the default page cannot disappear from kill-switch evidence.
Polygon trade mapping retains `i` as the published trade identity while continuity checks use a
separate per-ticker sequence domain for `q`, independent of execution venue. Sparse increasing
values remain valid, while duplicate or decreasing values across changing trade IDs and venues are
rejected by the shared trade collector. Because Polygon resets `q` each U.S. equities session, the
continuity key includes the America/New_York trading date; UTC midnight does not reset the stream.
Failover cleanup remains best effort, but failed depth or trade unsubscriptions are logged with the
provider and subscription identity so leaked quota-consuming streams remain observable.
The IB vendor runtime also exposes an entitlement-aware `IBDataServices` seam for scanner discovery,
contract details, option chains, news, fundamentals, tick-by-tick data, account P&L, market rules,
and depth-exchange metadata. Its request lineage begins `Unknown` and must retain the actual IB
live/frozen/delayed status, exchange, market rules, and subscription descriptor alongside any
materialized result. `IBDataResultMaterializer` is the Infrastructure-to-storage composition seam:
each worker requires an explicit tenant and company, consumes only that scoped source stream, and
commits each update to the same-scoped `IIBDataResultStore` before caching or publishing it to
operator readers. Unscoped materializer snapshots and streams fail closed; successful request
submission is not evidence of a live entitlement.
`IBDataServices` persists and publishes the initial owner-bound `Requested` state before transport
submission so a synchronous vendor callback cannot be overwritten by a stale initial projection.
Its legacy unscoped request/lineage snapshots, watches, and public update events expose only
explicitly ownerless requests; owner-bound requests remain visible solely through the matching
tenant/company snapshot/watch overloads and durable materialization paths.
Its richer request callbacks publish bounded, request-correlated ProviderSdk read-model updates for
option discovery, scanners, real-time bars, historical ticks, account/model-account P&L, and market
rules. Callbacks that do not correlate to an active `IBDataServices` request are ignored. Each returned
request and observation carries required provenance: provider and configured connection identity, source
and receipt times, reported entitlement/feed/availability, request descriptor,
provider-native identity, correlation, and a deterministic de-duplication key. Vendor SDK absence remains simulation/fail-closed and cannot advertise live IB capability.
The brokerage gateway template remains an obsolete copy-target, but its scaffold behavior is
deterministic: nonproduction discovery metadata, option-backed identity/capabilities, configurable
connection readiness, option-backed account/position reads, and in-memory open-order tracking let
copied providers and tests prove lifecycle behavior before replacing the template seams with broker
APIs.

Streaming failover state is updated from explicit success, failure, and latency signals in addition
to the periodic evaluator. Latency-triggered failover decisions use a bounded recent-sample window
and ignore impossible latency samples so stale spikes or malformed telemetry do not distort current
routing posture. Candidate backups must satisfy the same recent-latency threshold before selection,
so failover does not route into a provider that is already breaching the rule's SLA window.
Primary recovery uses that same latency threshold, so success pings alone cannot switch routing
back to a provider that still breaches the current rule window.
Cancellation is propagated as cancellation, not treated as a provider failure.
Backfill worker and queue orchestration consumes ProviderSdk-owned job descriptors and stores
dependency job IDs on each job so chained jobs resume only after all upstream dependencies complete.

ETL SFTP publishing is an Infrastructure adapter implementation of the Contracts-owned
`ISftpFilePublisher` port. Data Integration owns export behavior and composes the port; this layer
only owns transport connection, pinned host-key verification, directory creation, and upload
mechanics. SFTP source and destination definitions must provide a SHA-256 host-key fingerprint so
imports and exports fail closed before trusting a remote server identity.
Uploads go to a temporary remote name and are renamed into place; single-file and directory
publishes both honour `OverwriteIfExists`, and an upload or rename that fails removes its temporary
file on a best-effort basis.
SFTP source file patterns are `;`-separated wildcards (`*`, `?`) matched against the whole file name,
case-insensitive, the same way the local reader lists files; `*`, `trades_*.csv` and exact names now
behave the same over SFTP as on disk.
SFTP imports **and exports** resolve credentials through the same `ISftpCredentialResolver`:
`ResolveAsync` has source and destination overloads that share one secret model, so an `env:`
reference resolves identically on both sides. Before this the publisher passed
`destination.SecretRef` through verbatim, sending the literal text `env:VARIABLE` as the password
on the write side while the read side resolved it correctly.

`ISftpCapabilityService` provides runtime readiness diagnostics for sources and destinations alike
and exposes `RealSftpEnabled`, the build-time `EnableSftp` state. `SftpFilePublisher` evaluates
capability *before* opening any connection, so a default `EnableSftp=false` build reports the
readiness issues rather than surfacing the disabled stub's `NotSupportedException` as a transport
failure. Readiness delegates location validation to `SftpRemoteLocation.ParseRequired`, the same
parser the transfer path uses, so a destination cannot be reported ready and then rejected before
connecting. Readiness also rejects a malformed host-key fingerprint and an `env:` reference whose
variable is unset or empty, both of which would otherwise fail only after a job was accepted.

Sources additionally support explicit post-import handling (`leave`, `delete`, `archive`, `error`,
or `.done` marker) without weakening the pinned-host-key requirement. SFTP locations are strict
`sftp://` URIs with a host and absolute remote path; user info, query strings, fragments, traversal
segments, and files outside the configured source root are rejected before opening a session. Local and SFTP ETL source readers
discover both CSV and XLSX partner files by default, with semicolon-delimited file patterns for
scoped exchanges. Publisher uploads use temporary remote names and rename into place so readers do
not observe partial exports; the SSH.NET transfer calls remain synchronous, with cancellation
checked before sessions, listing, downloads, and each upload.

Broker statement imports hash the source file bytes and persist the resulting content hash with a
deterministic duplicate key derived from fund account, statement period, and source hash. Source
paths and original file names remain provenance metadata, not duplicate-detection inputs.

## Audit hardening (2026-11)

- **Backfill failover on timeouts.** `CompositeHistoricalDataProvider` and `CrossProviderValidator` rethrow `OperationCanceledException` only when the caller's token is cancelled. A provider-side timeout, such as `HttpClient.Timeout` surfacing as `TaskCanceledException`, now fails over to the next provider instead of ending the request.
- **Polygon trading-parameter backfill uses the system-ingest path.** `TradingParametersBackfillService` amends through `ISecurityMasterAmender` when the composed service exposes it. That keeps provider-sourced tick and lot sizes writable while `SecurityMasterWorkbench:RequireGovernedTermAmendments` refuses operator-direct amendments.

**Provider construction and credentials.** `ProviderFactory.CreateAndRegisterAllAsync`,
`InitializeProvidersAsync`, `ProviderRegistry.CreateStreamingClientAsync` and `WarmProvidersAsync`
read provider credentials first and construct inside the prepared scope. The synchronous
`CreateAndRegisterAll` and `CreateStreamingClient` remain for callers that cannot await.

**Brokerage hardening.** The Robinhood and Template gateways, and the Alpaca gateway when it has
no trade-updates stream, wait on a full execution-report channel instead of dropping the oldest
report. With a trade-updates stream the Alpaca gateway streams reports from it and nothing reads
the REST report channel, so that channel keeps dropping its oldest entry. One Alpaca path cannot
wait: a pending-modification report is returned to its caller and, if the channel is full, logged
as not published.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-INFRASTRUCTURE -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-INFRASTRUCTURE -->
| TODO | Title | Status | Priority |
| --- | --- | --- | --- |
| `TODO-SRC-INFRASTRUCTURE-001` | Complete W7 provider credential safety and read-only default checks | done | medium |
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~TracingIntegrationTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ProviderCompositionTests|FullyQualifiedName~ProviderCatalogCompositionTests|FullyQualifiedName~ProviderModuleCompositionTests" --logger "console;verbosity=normal"
```

## Change rules

Provider composition registers an instance-owned `IProviderCatalog` for application and endpoint
consumers. The legacy `ProviderCatalog` callback publication remains a process-startup compatibility
path; ordinary endpoint fixtures replace the registry and catalog with their own dependencies.

Do not add an Infrastructure to Application dependency. Provider abstractions should remain in ProviderSdk or Contracts.

## Related docs

- `docs/development/provider-implementation.md`
- `docs/reference/provider-capability-matrix.md`
- `docs/architecture/module-map.md`
- `docs/reference/provider-validation-matrix.md`

Alpaca statement activity snapshots retain a completeness cursor after successful pagination,
including newest activity ID, timestamp watermark, page count and retained record count. Failed or
repeated pagination tokens cannot produce a complete cursor. Broker statement imports continue
through the governed durable statement intake and recovery pipeline using external activity IDs.
