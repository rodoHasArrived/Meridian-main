# Meridian - Data Dictionary

**Version:** 2.1.0
**Reviewed:** 2026-12-16
**Schema Version:** 1

This document describes selected Meridian event contracts, field types, ranges, and provider codes.
The review date above records when the tables were last checked against source, not a fresh schema or
release certification. Follow the linked source types for the complete current contract; the runtime
envelope and JSONL serialization sections below distinguish those from compatibility DTOs.

---

## Table of Contents

1. [Event Container](#event-container)
2. [Core Event Types](#core-event-types)
   - [Trade](#trade)
   - [LOBSnapshot (L2 Order Book)](#lobsnapshot-l2-order-book)
   - [BboQuotePayload](#bboquotepayload)
   - [OrderFlowStatistics](#orderflowstatistics)
   - [IntegrityEvent](#integrityevent)
   - [DepthIntegrityEvent](#depthintegrityevent)
3. [Historical Event Types](#historical-event-types)
   - [HistoricalBar](#historicalbar)
   - [HistoricalQuote](#historicalquote)
   - [HistoricalTrade](#historicaltrade)
   - [HistoricalAuction](#historicalauction)
4. [Supporting Types](#supporting-types)
   - [OrderBookLevel](#orderbooklevel)
   - [AuctionPrice](#auctionprice)
5. [Adapter Input Models](#adapter-input-models)
   - [MarketTradeUpdate](#markettradeupdate)
   - [MarketQuoteUpdate](#marketquoteupdate)
   - [MarketDepthUpdate](#marketdepthupdate)
6. [Enumerations](#enumerations)
7. [Exchange Codes](#exchange-codes)
8. [Trade Conditions](#trade-conditions)
9. [Quote Conditions](#quote-conditions)
10. [Tape Identifiers](#tape-identifiers)
11. [JSON Serialization](#json-serialization)

---

## Event Container

### MarketEvent

The runtime container wraps market data payloads with provider, ordering, timing, and
canonicalization metadata. The table covers its persisted fields; source remains authoritative
for the complete model and computed properties.

**Runtime model:** [`Meridian.Domain.Events.MarketEvent`](../../src/Meridian.Domain/Events/MarketEvent.cs).
**Compatibility DTO:** [`MarketEventDto`](../../src/Meridian.Contracts/Domain/Events/MarketEvent.cs)
is a separate, narrower transport contract; its constructor still defaults `Source` to `IB`.
Runtime event factories require an explicit source; direct runtime construction defaults to
`UNKNOWN`, as defined in [`MarketDataSources`](../../src/Meridian.Contracts/Domain/MarketDataSources.cs).
**JSON discriminator:** the envelope's `type` identifies the event; `payload.kind` selects the
concrete polymorphic payload during deserialization.

| Field | Type | Description | Required | Valid Range | Default | Example |
|-------|------|-------------|----------|-------------|---------|---------|
| `Timestamp` | `DateTimeOffset` | Event timestamp; .NET tick precision is 100 ns, at most seven fractional-second digits | Yes | Any valid datetime | - | `2026-01-09T14:30:00.1234567Z` |
| `Symbol` | `string` | Trading symbol/ticker | Yes | Non-empty string | - | `"AAPL"`, `"SPY"` |
| `Type` | `MarketEventType` | Event type discriminator | Yes | See [MarketEventType](#marketeventtype) | - | `Trade` |
| `Payload` | `MarketEventPayload` | Non-null polymorphic payload; heartbeats use `HeartbeatPayload` | Yes | Must match event type | - | See event types below |
| `Sequence` | `long` | Sequence number for ordering and replay | No | >= 0 | `0` | `123456789` |
| `Source` | `string` | Provider identity, explicitly supplied by runtime factories | No for direct construction | Non-empty source identifier | `"UNKNOWN"` | `"ALPACA"`, `"NYSE"` |
| `SchemaVersion` | `byte` | Event schema version for compatibility | No | >= 1 | `1` | `1` |
| `Tier` | `MarketEventTier` | Processing tier classification | No | `Raw`, `Derived`, `Enriched`, `Processed` | `Raw` | `Raw` |
| `ExchangeTimestamp` | `DateTimeOffset?` | Original exchange timestamp when available | No | Valid datetime | `null` | Provider timestamp |
| `ReceivedAtUtc` | `DateTimeOffset` | Local wall-clock receive timestamp | No | Valid datetime | `default` | UTC receive time |
| `ReceivedAtMonotonic` | `long` | Local monotonic receive counter; interpreted using `Stopwatch.Frequency` | No | Counter ticks | `0` | Process-local timing counter |
| `CanonicalSymbol` / `CanonicalVenue` | `string?` | Resolved symbol and venue identities | No | Registry/mapping values | `null` | `AAPL`, `XNAS` |
| `CanonicalizationVersion` | `byte` | Version of canonicalization applied | No | Version byte | `0` | `1` |
| `SecurityId` | `Guid?` | Security Master cross-reference | No | Security identity | `null` | UUID |
| `TraceId` / `ParentSpanId` | `string?` | Trace context captured at pipeline ingress | No | Trace identifiers | `null` | OpenTelemetry context |
| `BackfillRevisionId` | `string?` | Content address of the retained backfill response that supplied a historical bar; written only when non-null | No | Content address | `null` | Backfill revision hash |

**JSON excerpt** (payload shortened; see serialization details below):
```json
{
  "timestamp": "2026-01-09T14:30:00.1234567Z",
  "symbol": "AAPL",
  "type": 3,
  "sequence": 123456789,
  "source": "ALPACA",
  "schemaVersion": 1,
  "tier": 0,
  "payload": {
    "kind": "trade",
    "price": 189.42,
    "size": 100,
    "venue": "XNAS"
  }
}
```

---

## Core Event Types

All event payloads inherit from `MarketEventPayload` abstract record and use JSON polymorphism via the `"kind"` discriminator property.

Field tables give enum members by name. The sample JSON below shows enum fields as the numbers the
storage serializer writes (see [Serialization Settings](#serialization-settings) and
[Enumerations](#enumerations) for the codes); `HistoricalPriceBasis` is the exception and is written
as its name.

### Trade

Represents a single executed trade (tick-by-tick trade print) with sequence validation.

**Location:** `src/Meridian.Contracts/Domain/Models/Trade.cs`
**JSON Kind:** `"trade"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | Exchange timestamp or observation time | Yes | Any valid datetime | No | `2026-01-09T14:30:00.123Z` |
| `Symbol` | `string` | Trading symbol | Yes | Non-empty, non-whitespace | No | `"AAPL"` |
| `Price` | `decimal` | Trade execution price | Yes | > 0 | No | `185.2500` |
| `Size` | `long` | Trade quantity in shares | Yes | >= 0 | No | `100` |
| `Aggressor` | `AggressorSide` | Side that initiated the trade | Yes | `Buy`, `Sell`, `Unknown` | No | `Buy` |
| `SequenceNumber` | `long` | Trade sequence for ordering | Yes | >= 0 | No | `12345` |
| `StreamId` | `string?` | Multi-stream reconciliation identifier | No | Any string | Yes | `"STREAM-001"` |
| `Venue` | `string?` | Exchange/venue identifier | No | Any string | Yes | `"XNAS"` |
| `RawConditions` | `string[]?` | Provider condition codes exactly as received | No | Provider codes | Yes | `["@", "I"]` |
| `CanonicalConditions` | `CanonicalTradeCondition[]?` | Conditions mapped from `RawConditions` by `EventCanonicalizer`; null until canonicalized | No | See [Trade Conditions](#trade-conditions) | Yes | Canonical members |

**Validation Rules:**
- `Price` must be greater than 0
- `Size` must be greater than or equal to 0
- `Symbol` cannot be null, empty, or whitespace

**Aggressor Inference Logic:**
- Trade price >= Best Ask → `Buy` aggressor
- Trade price <= Best Bid → `Sell` aggressor
- Otherwise → `Unknown`

**Sample JSON:**
```json
{
  "kind": "trade",
  "timestamp": "2026-01-09T14:30:00.123456789Z",
  "symbol": "AAPL",
  "price": 185.2500,
  "size": 100,
  "aggressor": 1,
  "sequenceNumber": 12345,
  "streamId": "STREAM-001",
  "venue": "XNAS"
}
```

---

### LOBSnapshot (L2 Order Book)

Full Level-2 order book state snapshot with bid/ask ladders.

**Location:** `src/Meridian.Contracts/Domain/Models/LOBSnapshot.cs`
**JSON Kind:** `"l2"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | Snapshot timestamp | Yes | Any valid datetime | No | `2026-01-09T14:30:00Z` |
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `Bids` | `IReadOnlyList<OrderBookLevel>` | Bid levels (best-to-worst, Level 0 = best) | Yes | - | No | See [OrderBookLevel](#orderbooklevel) |
| `Asks` | `IReadOnlyList<OrderBookLevel>` | Ask levels (best-to-worst, Level 0 = best) | Yes | - | No | See [OrderBookLevel](#orderbooklevel) |
| `MidPrice` | `decimal?` | Derived mid-price: (BestBid + BestAsk) / 2 | No | > 0 | Yes | `185.2475` |
| `MicroPrice` | `decimal?` | Size-weighted mid-price | No | > 0 | Yes | `185.2480` |
| `Imbalance` | `decimal?` | Top-of-book imbalance: (BidSize - AskSize) / (BidSize + AskSize) | No | -1.0 to 1.0 | Yes | `0.25` |
| `MarketState` | `MarketState` | Current market trading state | No | See [MarketState](#marketstate) | No | `Normal` |
| `SequenceNumber` | `long` | Replay continuity sequence | No | >= 0 | No | `12345` |
| `StreamId` | `string?` | Multi-source reconciliation ID | No | Any string | Yes | `"DEPTH-001"` |
| `Venue` | `string?` | Exchange identifier | No | Any string | Yes | `"XNAS"` |

**Calculated Properties:**
- `MidPrice` = (BestBid.Price + BestAsk.Price) / 2 when both sides present
- `Imbalance` = (BidSize - AskSize) / (BidSize + AskSize) at top-of-book

**Sample JSON:**
```json
{
  "kind": "l2",
  "timestamp": "2026-01-09T14:30:00Z",
  "symbol": "AAPL",
  "bids": [
    { "side": 0, "level": 0, "price": 185.24, "size": 500 },
    { "side": 0, "level": 1, "price": 185.23, "size": 300 }
  ],
  "asks": [
    { "side": 1, "level": 0, "price": 185.25, "size": 400 },
    { "side": 1, "level": 1, "price": 185.26, "size": 600 }
  ],
  "midPrice": 185.245,
  "imbalance": 0.111,
  "marketState": 0,
  "sequenceNumber": 12345
}
```

---

### BboQuotePayload

Best Bid and Offer (BBO/NBBO) snapshot with calculated spread and mid-price.

**Location:** `src/Meridian.Contracts/Domain/Models/BboQuotePayload.cs`
**JSON Kind:** `"bbo"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | Quote timestamp | Yes | Any valid datetime | No | `2026-01-09T14:30:00Z` |
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `BidPrice` | `decimal` | Best bid price | Yes | >= 0 | No | `185.24` |
| `BidSize` | `long` | Best bid quantity | Yes | >= 0 | No | `500` |
| `AskPrice` | `decimal` | Best ask price | Yes | >= 0 | No | `185.25` |
| `AskSize` | `long` | Best ask quantity | Yes | >= 0 | No | `400` |
| `MidPrice` | `decimal?` | Calculated (BidPrice + AskPrice) / 2 | No | > 0 | Yes | `185.245` |
| `Spread` | `decimal?` | Calculated AskPrice - BidPrice | No | >= 0 | Yes | `0.01` |
| `SequenceNumber` | `long` | Per-symbol sequence number | Yes | >= 0 | No | `12345` |
| `StreamId` | `string?` | Stream identifier | No | Any string | Yes | `"QUOTE-001"` |
| `Venue` | `string?` | Exchange identifier | No | Any string | Yes | `"XNAS"` |
| `IsProviderSequence` | `bool` | `true` when `SequenceNumber` came from the provider's feed (gap detection is meaningful); `false` when a local per-symbol counter assigned it | No | `true`, `false` | No | `false` |

**Calculation Rules:**
- `MidPrice` and `Spread` are populated only when:
  - `BidPrice > 0`
  - `AskPrice > 0`
  - `AskPrice >= BidPrice`

**Sample JSON:**
```json
{
  "kind": "bbo",
  "timestamp": "2026-01-09T14:30:00Z",
  "symbol": "AAPL",
  "bidPrice": 185.24,
  "bidSize": 500,
  "askPrice": 185.25,
  "askSize": 400,
  "midPrice": 185.245,
  "spread": 0.01,
  "sequenceNumber": 12345
}
```

---

### OrderFlowStatistics

Rolling order-flow statistics derived from recent trades including VWAP, imbalance, and volume splits.

**Location:** `src/Meridian.Contracts/Domain/Models/OrderFlowStatistics.cs`
**JSON Kind:** `"orderflow"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | Statistics timestamp | Yes | Any valid datetime | No | `2026-01-09T14:30:00Z` |
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `BuyVolume` | `long` | Cumulative volume of aggressor-buy trades | Yes | >= 0 | No | `50000` |
| `SellVolume` | `long` | Cumulative volume of aggressor-sell trades | Yes | >= 0 | No | `45000` |
| `UnknownVolume` | `long` | Volume with unknown aggressor | Yes | >= 0 | No | `5000` |
| `VWAP` | `decimal` | Volume-weighted average price | Yes | > 0 | No | `185.2467` |
| `Imbalance` | `decimal` | Ratio: (BuyVolume - SellVolume) / TotalVolume | Yes | -1.0 to 1.0 | No | `0.05` |
| `TradeCount` | `ushort` | Number of trades in rolling window | Yes | >= 0 | No | `1234` |
| `SequenceNumber` | `long` | Event sequence number | Yes | >= 0 | No | `12345` |
| `StreamId` | `string?` | Stream identifier | No | Any string | Yes | `"FLOW-001"` |
| `Venue` | `string?` | Exchange identifier | No | Any string | Yes | `"XNAS"` |

**Calculation Formulas:**
- `TotalVolume` = BuyVolume + SellVolume + UnknownVolume
- `Imbalance` = (BuyVolume - SellVolume) / TotalVolume
- `VWAP` = Σ(Price × Size) / Σ(Size)

**Emission:** Generated after each trade by `TradeDataCollector`

**Sample JSON:**
```json
{
  "kind": "orderflow",
  "timestamp": "2026-01-09T14:30:00Z",
  "symbol": "AAPL",
  "buyVolume": 50000,
  "sellVolume": 45000,
  "unknownVolume": 5000,
  "vwap": 185.2467,
  "imbalance": 0.05,
  "tradeCount": 1234,
  "sequenceNumber": 12345
}
```

---

### IntegrityEvent

Data integrity and continuity anomalies for trade sequences.

**Location:** `src/Meridian.Contracts/Domain/Models/IntegrityEvent.cs`
**JSON Kind:** `"integrity"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | When anomaly was detected | Yes | Any valid datetime | No | `2026-01-09T14:30:00Z` |
| `Symbol` | `string` | Affected trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `Severity` | `IntegritySeverity` | Severity level of the anomaly | Yes | `Info`, `Warning`, `Error` | No | `Error` |
| `Description` | `string` | Human-readable error message | Yes | Non-empty | No | `"Sequence gap: expected 12346 but received 12350."` |
| `ErrorCode` | `ushort?` | Numeric error code | No | See table below | Yes | `1001` |
| `SequenceNumber` | `long` | Received/anomalous sequence number | Yes | >= 0 | No | `12350` |
| `StreamId` | `string?` | Stream identifier | No | Any string | Yes | `"TRADE-001"` |
| `Venue` | `string?` | Exchange identifier | No | Any string | Yes | `"XNAS"` |

**Error Codes:**

| Code | Name | Severity | Description |
|------|------|----------|-------------|
| `1001` | SequenceGap | `Error` | Gap in sequence numbers (expected vs. received) |
| `1002` | OutOfOrder | `Warning` | Message received out of sequence order |
| `1003` | InvalidSymbol | `Error` | Symbol failed format validation |
| `1004` | InvalidSequenceNumber | `Error` | Sequence number rejected as invalid |
| `1005` | UnresolvedSymbol | `Warning` | Canonicalization found no canonical mapping for the provider symbol |
| `1006` | CanonicalizationHardFail | `Error` | Canonicalization failed because required fields are missing |
| `1007` | ResyncRequested | `Error` | Resync requested for the stream (emitted by `MarketEvent.ResyncRequested`) |
| `1008` | MissingSource | `Error` | Ingress update without a provider source was rejected |
| `1009` | UnremediatedCoverageGap | `Warning` | Known coverage gap deliberately left unremediated; `SequenceNumber` is `0` |
| `1010` | ProviderFailover | `Warning` | Coverage-uncertain window while a composite client fails over between providers; `SequenceNumber` is `0` |

**Factory Methods:**
- `IntegrityEvent.SequenceGap(timestamp, symbol, expectedNext, received)` → ErrorCode: 1001
- `IntegrityEvent.OutOfOrder(timestamp, symbol, lastSeq, received)` → ErrorCode: 1002
- `IntegrityEvent.InvalidSymbol(timestamp, symbol, reason, sequenceNumber)` → ErrorCode: 1003
- `IntegrityEvent.InvalidSequenceNumber(timestamp, symbol, sequenceNumber, reason)` → ErrorCode: 1004
- `IntegrityEvent.UnresolvedSymbol(timestamp, symbol, provider, sequenceNumber)` → ErrorCode: 1005
- `IntegrityEvent.CanonicalizationHardFail(timestamp, symbol, reason, sequenceNumber)` → ErrorCode: 1006
- `MarketEvent.ResyncRequested(timestamp, symbol, reason, source)` → ErrorCode: 1007 (wraps an `IntegrityEvent`)
- `IntegrityEvent.MissingSource(timestamp, symbol, updateKind, sequenceNumber)` → ErrorCode: 1008
- `IntegrityEvent.UnremediatedCoverageGap(timestamp, symbol, provider, gapStart, gapEnd, reason)` → ErrorCode: 1009
- `IntegrityEvent.ProviderFailover(timestamp, symbol, fromProvider, toProvider, reason, windowStart, windowEnd)` → ErrorCode: 1010

**Sample JSON:**
```json
{
  "kind": "integrity",
  "timestamp": "2026-01-09T14:30:00Z",
  "symbol": "AAPL",
  "severity": 2,
  "description": "Sequence gap: expected 12346 but received 12350.",
  "errorCode": 1001,
  "sequenceNumber": 12350
}
```

---

### DepthIntegrityEvent

Order book integrity violations (gaps, out-of-order, invalid positions, stale data).

**Location:** `src/Meridian.Contracts/Domain/Models/DepthIntegrityEvent.cs`
**JSON Kind:** `"depth_integrity"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | When violation was detected | Yes | Any valid datetime | No | `2026-01-09T14:30:00Z` |
| `Symbol` | `string` | Affected trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `Kind` | `DepthIntegrityKind` | Type of integrity violation; JSON name `integrityKind` because `kind` is the payload discriminator | Yes | See [DepthIntegrityKind](#depthintegritykind) | No | `Gap` |
| `Description` | `string` | Detailed error description | Yes | Non-empty | No | `"Gap at position 5"` |
| `Position` | `ushort` | Level/position of offending update | Yes | >= 0 | No | `5` |
| `Operation` | `DepthOperation` | Operation that caused the violation | Yes | `Insert`, `Update`, `Delete` | No | `Insert` |
| `Side` | `OrderBookSide` | Bid or Ask side | Yes | `Bid`, `Ask` | No | `Bid` |
| `SequenceNumber` | `long` | Violation sequence number | Yes | >= 0 | No | `12345` |
| `StreamId` | `string?` | Stream identifier | No | Any string | Yes | `"DEPTH-001"` |
| `Venue` | `string?` | Exchange identifier | No | Any string | Yes | `"XNAS"` |

**Response:** Symbol is frozen until operator calls `ResetSymbolStream(symbol)`

**Sample JSON:**
```json
{
  "kind": "depth_integrity",
  "timestamp": "2026-01-09T14:30:00Z",
  "symbol": "AAPL",
  "integrityKind": 2,
  "description": "Gap detected at position 5 on Bid side",
  "position": 5,
  "operation": 0,
  "side": 0,
  "sequenceNumber": 12345
}
```

---

## Historical Event Types

Event types for historical/backfill data from various providers.

The calculated properties listed for these types are plain getters without `[JsonIgnore]`, so the
serializer writes them alongside the stored fields. The samples omit them for brevity.

### HistoricalBar

Daily OHLCV (Open-High-Low-Close-Volume) bars from backfill providers.

**Location:** `src/Meridian.Contracts/Domain/Models/HistoricalBar.cs`
**JSON Kind:** `"historical_bar"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `SessionDate` | `DateOnly` | Trading session date | Yes | Valid date | No | `2026-01-08` |
| `Open` | `decimal` | Opening price | Yes | > 0 | No | `185.00` |
| `High` | `decimal` | Highest price during session | Yes | > 0 | No | `186.50` |
| `Low` | `decimal` | Lowest price during session | Yes | > 0 | No | `184.25` |
| `Close` | `decimal` | Closing price | Yes | > 0 | No | `185.75` |
| `Volume` | `long` | Total volume during session, without any fraction | Yes | >= 0 | No | `45000000` |
| `ExactVolume` | `decimal?` | The reported volume when `Volume` dropped a fraction of it; omitted when null | No | >= 0 | Yes | `1234.5` |
| `Source` | `string` | Provider name | No | Non-empty | No | `"stooq"` |
| `SequenceNumber` | `long` | Event sequence | No | >= 0 | No | `1` |
| `IsAdjusted` | `bool?` | Legacy coarse adjustment flag; derived from `PriceBasis` when a basis is declared | No | `true`, `false` | Yes | `false` |
| `PriceBasis` | `HistoricalPriceBasis` | Declared basis of the whole OHLC set: `Unknown`, `Raw`, `SplitAdjusted`, `DividendAdjusted`, `FullyAdjusted`. Written as the name by a custom converter; omitted when `Unknown` | No | See values | No | `"Raw"` |
| `AggregateWindow` | `HistoricalAggregateWindow?` | Optional provider window evidence (`StartUtc`, `RequestedInterval`, `Duration`, `Session`, `Delayed`); omitted when null | No | - | Yes | - |

**Validation Rules:**
- All OHLC values must be > 0
- `Low` <= `Open`, `Close`, `High`
- `High` >= `Open`, `Close`, `Low`
- `Volume` >= 0
- `PriceBasis` must be a defined value, and a non-null `IsAdjusted` must agree with it (`Raw` → `false`; any adjusted basis → `true`)

**Calculated Properties:**
- `Range`, `BodySize`, `IsBullish`, `IsBearish`, `ChangePercent`, `TypicalPrice`, `Notional` (Close × `ExactVolume`, or `Volume` when there is none)
- `Quantity` (`ExactVolume`, or `Volume` when there is none) is not serialized

**Helper Methods:**
- `ToTimestampUtc()`: Converts SessionDate to DateTimeOffset at UTC midnight

**Sample JSON:**
```json
{
  "kind": "historical_bar",
  "symbol": "AAPL",
  "sessionDate": "2026-01-08",
  "open": 185.00,
  "high": 186.50,
  "low": 184.25,
  "close": 185.75,
  "volume": 45000000,
  "source": "stooq",
  "sequenceNumber": 1
}
```

---

### HistoricalQuote

National Best Bid and Offer (NBBO) quote data from historical providers.

**Location:** `src/Meridian.Contracts/Domain/Models/HistoricalQuote.cs`
**JSON Kind:** `"historical_quote"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `Timestamp` | `DateTimeOffset` | Quote timestamp | Yes | Any valid datetime | No | `2026-01-08T14:30:00Z` |
| `BidExchange` | `string` | Exchange with best bid | Yes | Exchange code | No | `"XNAS"` |
| `BidPrice` | `decimal` | Best bid price | Yes | >= 0 | No | `185.24` |
| `BidSize` | `long` | Best bid quantity | Yes | >= 0 | No | `500` |
| `AskExchange` | `string` | Exchange with best ask | Yes | Exchange code | No | `"XNYS"` |
| `AskPrice` | `decimal` | Best ask price | Yes | >= 0 | No | `185.25` |
| `AskSize` | `long` | Best ask quantity | Yes | >= 0 | No | `400` |
| `Conditions` | `string[]?` | Quote condition codes | No | See [Quote Conditions](#quote-conditions) | Yes | `["Q"]` |
| `Tape` | `string?` | Tape identifier | No | See [Tape Identifiers](#tape-identifiers) | Yes | `"A"` |
| `Source` | `string` | Provider name | No | Non-empty | No | `"alpaca"` |
| `SequenceNumber` | `long` | Event sequence | No | >= 0 | No | `12345` |

**Calculated Properties:**
- `Spread` = AskPrice - BidPrice
- `MidPrice` = (AskPrice + BidPrice) / 2
- `SpreadBps` = (Spread / MidPrice) * 10000 (spread in basis points)

**Sample JSON:**
```json
{
  "kind": "historical_quote",
  "symbol": "AAPL",
  "timestamp": "2026-01-08T14:30:00Z",
  "bidExchange": "XNAS",
  "bidPrice": 185.24,
  "bidSize": 500,
  "askExchange": "XNYS",
  "askPrice": 185.25,
  "askSize": 400,
  "conditions": ["Q"],
  "tape": "A",
  "source": "alpaca",
  "sequenceNumber": 12345
}
```

---

### HistoricalTrade

Individual executed trades from historical data providers.

**Location:** `src/Meridian.Contracts/Domain/Models/HistoricalTrade.cs`
**JSON Kind:** `"historical_trade"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `Timestamp` | `DateTimeOffset` | Trade timestamp | Yes | Any valid datetime | No | `2026-01-08T14:30:00Z` |
| `Exchange` | `string` | Exchange where trade occurred | Yes | Exchange code | No | `"XNAS"` |
| `Price` | `decimal` | Trade price | Yes | > 0 | No | `185.25` |
| `Size` | `long` | Trade quantity | Yes | > 0 | No | `100` |
| `TradeId` | `string` | Trade identifier; see `TradeIdSource` for whether it is the provider's own | Yes | Non-empty | No | `"T123456789"` |
| `TradeIdSource` | `HistoricalTradeIdSource` | Where `TradeId` came from: `Unspecified` (0, older records), `ProviderNative` (1) or `RetrievalLocal` (2, a placeholder unique only within one retrieval) | No | `0`–`2` | No | `1` |
| `Conditions` | `string[]?` | Trade condition codes | No | See [Trade Conditions](#trade-conditions) | Yes | `["@", "F"]` |
| `Tape` | `string?` | Tape identifier | No | See [Tape Identifiers](#tape-identifiers) | Yes | `"A"` |
| `Source` | `string` | Provider name | No | Non-empty | No | `"alpaca"` |
| `SequenceNumber` | `long` | Event sequence | No | >= 0 | No | `12345` |

**Calculated Properties:**
- `NotionalValue` = Price * Size

**Validation Rules:**
- `Symbol` and `TradeId` required and non-empty
- `Price` > 0
- `Size` > 0
- Only a `ProviderNative` `TradeId` identifies a market transaction. A `RetrievalLocal` placeholder
  (Alpaca writes `retrieval-local:<n>`) must not be used to match or deduplicate trades across retrievals.

**Sample JSON:**
```json
{
  "kind": "historical_trade",
  "symbol": "AAPL",
  "timestamp": "2026-01-08T14:30:00.123456789Z",
  "exchange": "XNAS",
  "price": 185.25,
  "size": 100,
  "tradeId": "T123456789",
  "tradeIdSource": 1,
  "conditions": ["@"],
  "tape": "A",
  "source": "alpaca",
  "sequenceNumber": 12345
}
```

---

### HistoricalAuction

Opening and closing auction information for trading sessions.

**Location:** `src/Meridian.Contracts/Domain/Models/HistoricalAuction.cs`
**JSON Kind:** `"historical_auction"`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Symbol` | `string` | Trading symbol | Yes | Non-empty | No | `"AAPL"` |
| `SessionDate` | `DateOnly` | Trading session date | Yes | Valid date | No | `2026-01-08` |
| `OpeningAuctions` | `IReadOnlyList<AuctionPrice>` | Opening auction prices | Yes | - | No | See [AuctionPrice](#auctionprice) |
| `ClosingAuctions` | `IReadOnlyList<AuctionPrice>` | Closing auction prices | Yes | - | No | See [AuctionPrice](#auctionprice) |
| `Source` | `string` | Provider name | No | Non-empty | No | `"alpaca"` |
| `SequenceNumber` | `long` | Event sequence | No | >= 0 | No | `1` |

**Calculated Properties:**
- `PrimaryOpenPrice`: First opening auction price
- `PrimaryOpenVolume`: First opening auction volume
- `PrimaryClosePrice`: First closing auction price
- `PrimaryCloseVolume`: First closing auction volume
- `TotalOpeningVolume`: Sum of all opening auction sizes
- `TotalClosingVolume`: Sum of all closing auction sizes

**Sample JSON:**
```json
{
  "kind": "historical_auction",
  "symbol": "AAPL",
  "sessionDate": "2026-01-08",
  "openingAuctions": [
    { "timestamp": "2026-01-08T14:30:00Z", "price": 185.00, "size": 50000, "exchange": "XNAS" }
  ],
  "closingAuctions": [
    { "timestamp": "2026-01-08T21:00:00Z", "price": 185.75, "size": 75000, "exchange": "XNAS" }
  ],
  "source": "alpaca",
  "sequenceNumber": 1
}
```

---

## Supporting Types

### OrderBookLevel

Represents a single price level in the order book.

**Location:** `src/Meridian.Contracts/Domain/Models/OrderBookLevel.cs`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Side` | `OrderBookSide` | Bid or Ask | Yes | `Bid`, `Ask` | No | `Bid` |
| `Level` | `ushort` | Level in book (0 = best) | Yes | >= 0 | No | `0` |
| `Price` | `decimal` | Price at this level | Yes | > 0 | No | `185.24` |
| `Size` | `decimal` | Total quantity at this level | Yes | >= 0 | No | `500` |
| `MarketMaker` | `string?` | Market maker identifier (NASDAQ) | No | Any string | Yes | `"GSCO"` |

**Sample JSON:**
```json
{
  "side": 0,
  "level": 0,
  "price": 185.24,
  "size": 500,
  "marketMaker": "GSCO"
}
```

---

### AuctionPrice

Represents a single auction price point.

**Location:** `src/Meridian.Contracts/Domain/Models/HistoricalAuction.cs`

| Field | Type | Description | Required | Valid Range | Nullable | Example |
|-------|------|-------------|----------|-------------|----------|---------|
| `Timestamp` | `DateTimeOffset` | Auction timestamp | Yes | Any valid datetime | No | `2026-01-08T14:30:00Z` |
| `Price` | `decimal` | Auction price | Yes | > 0 | No | `185.00` |
| `Size` | `long` | Auction quantity | Yes | >= 0 | No | `50000` |
| `Exchange` | `string?` | Exchange identifier | No | Exchange code | Yes | `"XNAS"` |
| `Condition` | `string?` | Auction condition | No | Any string | Yes | `"O"` |

---

## Adapter Input Models

These models are used as normalized inputs to collectors but are not stored as event payloads.

### MarketTradeUpdate

**Location:** `src/Meridian.Domain/Models/MarketTradeUpdate.cs`

Input to `TradeDataCollector`; converted to `Trade` payload.

| Field | Type | Description |
|-------|------|-------------|
| `Timestamp` | `DateTimeOffset` | Trade timestamp |
| `Symbol` | `string` | Trading symbol |
| `Price` | `decimal` | Trade price |
| `Size` | `long` | Trade size |
| `Aggressor` | `AggressorSide` | Aggressor side |
| `SequenceNumber` | `long` | Sequence number |
| `StreamId` | `string?` | Stream identifier |
| `Venue` | `string?` | Exchange identifier |
| `RawConditions` | `string[]?` | Provider condition codes as received |
| `Source` | `string?` | Provider identity stamped at the adapter; a sourceless update is rejected with integrity code `1008` |
| `SequenceIsContiguous` | `bool` | Whether the provider's sequence domain is dense; `false` keeps out-of-order checks but stops gap reports (default `true`) |
| `SequenceStreamId` | `string?` | Overrides `StreamId`/`Venue` for the collector's continuity and order-flow state |
| `SequenceSessionDate` | `DateOnly?` | Provider-market session date that scopes a sequence the provider resets each session |

---

### MarketQuoteUpdate

**Location:** `src/Meridian.Contracts/Domain/Models/MarketQuoteUpdate.cs`

Input to `QuoteCollector`; converted to `BboQuotePayload`.

| Field | Type | Description |
|-------|------|-------------|
| `Timestamp` | `DateTimeOffset` | Quote timestamp |
| `Symbol` | `string` | Trading symbol |
| `BidPrice` | `decimal` | Best bid price |
| `BidSize` | `long` | Best bid size |
| `AskPrice` | `decimal` | Best ask price |
| `AskSize` | `long` | Best ask size |
| `SequenceNumber` | `long?` | Sequence number |
| `StreamId` | `string?` | Stream identifier |
| `Venue` | `string?` | Exchange identifier |
| `Source` | `string?` | Provider identity stamped at the adapter; a sourceless update is rejected with integrity code `1008` |

---

### MarketDepthUpdate

**Location:** `src/Meridian.Domain/Models/MarketDepthUpdate.cs`

Input to `MarketDepthCollector`; applied to order book state.

| Field | Type | Description |
|-------|------|-------------|
| `Timestamp` | `DateTimeOffset` | Update timestamp |
| `Symbol` | `string` | Trading symbol |
| `Position` | `ushort` | Level position in book |
| `Operation` | `DepthOperation` | Insert, Update, or Delete |
| `Side` | `OrderBookSide` | Bid or Ask |
| `Price` | `decimal` | Price at level |
| `Size` | `decimal` | Size at level |
| `MarketMaker` | `string?` | Market maker ID |
| `SequenceNumber` | `long` | Sequence number |
| `StreamId` | `string?` | Stream identifier |
| `Venue` | `string?` | Exchange identifier |
| `Source` | `string?` | Provider identity stamped at the adapter; a sourceless update is rejected with integrity code `1008` |

---

## Enumerations

### MarketEventType

Discriminator for event types in the `MarketEvent` container.

**Location:** `src/Meridian.Contracts/Domain/Enums/MarketEventType.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Unknown` | `0` | Unknown or uninitialized event type |
| `L2Snapshot` | `1` | Level-2 order book snapshot |
| `BboQuote` | `2` | Best bid/offer quote |
| `Trade` | `3` | Trade execution |
| `OrderFlow` | `4` | Order flow statistics |
| `Heartbeat` | `5` | Connection heartbeat |
| `ConnectionStatus` | `6` | Connection state change |
| `Integrity` | `7` | Data integrity event |
| `HistoricalBar` | `8` | Historical OHLCV bar |
| `HistoricalQuote` | `9` | Historical NBBO quote |
| `HistoricalTrade` | `10` | Historical trade print |
| `HistoricalAuction` | `11` | Historical auction data |
| `AggregateBar` | `12` | Real-time aggregate OHLCV bar |
| `Quote` | `13` | Quote update event |
| `Depth` | `14` | Order book depth update |
| `OptionQuote` | `15` | Option quote with greeks/IV |
| `OptionTrade` | `16` | Option trade execution |
| `OptionGreeks` | `17` | Option greeks snapshot |
| `OptionChain` | `18` | Option chain snapshot |
| `OpenInterest` | `19` | Option open interest update |
| `OrderAdd` | `20` | Order added to the venue order book |
| `OrderModify` | `21` | Existing order modified (price, size or flags) |
| `OrderCancel` | `22` | Existing order cancelled (full or partial) |
| `OrderExecute` | `23` | Resting order executed (full or partial fill) |
| `OrderReplace` | `24` | Venue-side replace that reassigns the order identifier |

---

### AggressorSide

Indicates which side initiated a trade.

**Location:** `src/Meridian.Contracts/Domain/Enums/AggressorSide.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Unknown` | `0` | Unable to determine aggressor |
| `Buy` | `1` | Buyer-initiated (hit the ask) |
| `Sell` | `2` | Seller-initiated (hit the bid) |

**Inference Logic:**
- Trade price >= Ask price → `Buy`
- Trade price <= Bid price → `Sell`
- Otherwise → `Unknown`

---

### OrderBookSide

Order book side indicator.

**Location:** `src/Meridian.Contracts/Domain/Enums/OrderBookSide.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Bid` | `0` | Buy side / demand |
| `Ask` | `1` | Sell side / supply |

---

### DepthOperation

Order book update operation type.

**Location:** `src/Meridian.Contracts/Domain/Enums/DepthOperation.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Insert` | `0` | Insert new level at position |
| `Update` | `1` | Update existing level |
| `Delete` | `2` | Remove level at position |

**Note:** Aligns with Interactive Brokers conventions.

---

### IntegritySeverity

Severity level for integrity events.

**Location:** `src/Meridian.Contracts/Domain/Enums/IntegritySeverity.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Info` | `0` | Informational only |
| `Warning` | `1` | Potential issue, non-critical |
| `Error` | `2` | Error requiring attention |
| `Critical` | `3` | Critical error (F# only) |

---

### DepthIntegrityKind

Type of order book integrity violation.

**Location:** `src/Meridian.Contracts/Domain/Enums/DepthIntegrityKind.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Ok` | `0` | No integrity issue detected |
| `Unknown` | `1` | Unknown violation type |
| `Gap` | `2` | Gap in order book levels |
| `OutOfOrder` | `3` | Updates received out of order |
| `InvalidPosition` | `4` | Invalid position index |
| `Stale` | `5` | Data is stale/outdated |

---

### MarketState

Current trading state of the market.

**Location:** `src/Meridian.Contracts/Domain/Enums/MarketState.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Normal` | `0` | Normal trading |
| `Closed` | `1` | Market closed |
| `Halted` | `2` | Trading halted |
| `Unknown` | `3` | Unknown state |
| `PreMarket` | `4` | Pre-market trading session |
| `AfterHours` | `5` | After-hours trading session |
| `Auction` | `6` | Market is in an auction phase |

---

### MarketEventTier

Processing tier classification for events.

**Location:** `src/Meridian.Contracts/Domain/Enums/MarketEventTier.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Raw` | `0` | Raw events from data source |
| `Derived` | `1` | Enriched/calculated events |
| `Enriched` | `2` | Canonicalized symbol, conditions, and venue |
| `Processed` | `3` | All processing stages complete |

---

### ConnectionStatus

Connection state for data providers.

**Location:** `src/Meridian.Contracts/Domain/Enums/ConnectionStatus.cs`

| Value | Code | Description |
|-------|------|-------------|
| `Disconnected` | `0` | Not connected |
| `Connecting` | `1` | Connection in progress |
| `Connected` | `2` | Successfully connected |
| `Reconnecting` | `3` | Attempting reconnection |
| `Faulted` | `4` | Connection failed/faulted |

---

## Exchange Codes

Standard exchange identifiers used in the system. Based on Market Identifier Codes (MIC).

| Code | Exchange Name | Description |
|------|---------------|-------------|
| `XNAS` | NASDAQ Stock Market | Primary NASDAQ listing venue |
| `XNYS` | New York Stock Exchange | Primary NYSE listing venue |
| `ARCX` | NYSE Arca | NYSE Arca electronic exchange |
| `XASE` | NYSE American (AMEX) | NYSE American (formerly AMEX) |
| `BATS` | CBOE BZX Exchange | Cboe BZX Exchange |
| `BATY` | CBOE BYX Exchange | Cboe BYX Exchange |
| `EDGA` | CBOE EDGA Exchange | Cboe EDGA Exchange |
| `EDGX` | CBOE EDGX Exchange | Cboe EDGX Exchange |
| `IEXG` | IEX Exchange | Investors Exchange |
| `XCHI` | Chicago Stock Exchange | Chicago Stock Exchange |
| `XPHL` | NASDAQ OMX PHLX | NASDAQ PHLX (Philadelphia) |
| `XBOS` | NASDAQ OMX BX | NASDAQ BX (Boston) |
| `MEMX` | Members Exchange | Members Exchange |
| `LTSE` | Long-Term Stock Exchange | Long-Term Stock Exchange |

**Usage:** Exchange codes appear in the `Exchange`, `BidExchange`, `AskExchange`, and `Venue` fields.

---

## Trade Conditions

Trade condition codes indicating special circumstances of a trade. May appear in the `Conditions` array field.

This table is a generic consolidated-tape reference for reading raw codes. It is not the mapping the
pipeline applies: `ConditionCodeMapper` maps each provider's raw codes to
[`CanonicalTradeCondition`](../../src/Meridian.Contracts/Domain/Enums/CanonicalTradeCondition.cs) values
using the per-provider tables in [`config/condition-codes.json`](../../config/condition-codes.json), and
those meanings can differ by provider (for example, the `ALPACA` table maps `I` to `Intermarket_Sweep`,
`U` to `OddLot`, `H` to `Halted` and `7` to `Acquisition`, and has no entry for `F`). Use
`Trade.CanonicalConditions` for cross-provider filtering.

| Code | Name | Description |
|------|------|-------------|
| `@` | Regular Sale | Standard trade, included in last sale price |
| `A` | Acquisition | Trade resulting from acquisition |
| `B` | Bunched Trade | Multiple orders executed as single trade |
| `C` | Cash Sale | Same-day settlement |
| `D` | Distribution | Distribution trade |
| `E` | Automatic Execution | Electronically executed |
| `F` | Intermarket Sweep | Intermarket sweep order |
| `G` | Opening/Reopening Trade Detail | Opening or reopening print |
| `H` | Intraday Trade Detail | Intraday trade detail |
| `I` | CAP Election Trade | CAP election trade |
| `K` | Rule 155 Trade (NYSE AMEX) | NYSE AMEX Rule 155 trade |
| `L` | Sold Last | Reported late, out of sequence |
| `M` | Market Center Close Price | Market center official close |
| `N` | Next Day | Next day settlement |
| `O` | Opening Trade Detail | Opening trade detail |
| `P` | Prior Reference Price | Prior reference price |
| `Q` | Market Center Open Price | Market center official open |
| `R` | Seller | Seller's option |
| `S` | Split Trade | Trade split across multiple reports |
| `T` | Form T | Extended hours trade (Form T) |
| `U` | Extended Trading Hours (Sold Out of Sequence) | Extended hours, out of sequence |
| `V` | Contingent Trade | Contingent trade |
| `W` | Average Price Trade | Average price trade |
| `X` | Cross Trade | Cross trade |
| `Y` | Yellow Flag Regular Trade | Yellow flag regular trade |
| `Z` | Sold (Out of Sequence) | Reported out of sequence |
| `1` | Stopped Stock (Regular Trade) | Stopped stock |
| `4` | Derivatively Priced | Derivatively priced |
| `5` | Re-Opening Prints | Re-opening prints |
| `6` | Closing Prints | Closing prints |
| `7` | Qualified Contingent Trade | QCT trade |
| `8` | Placeholder For 611 Exempt | Reg NMS 611 exempt |
| `9` | Corrected Consolidated Close | Corrected consolidated close |

**Important Notes:**
- Multiple conditions can apply to a single trade
- Condition `@` (Regular Sale) is the most common
- Conditions `T` and `U` indicate extended hours trading
- Conditions `L`, `U`, `Z` indicate out-of-sequence reporting

---

## Quote Conditions

Quote condition codes indicating special circumstances of a quote. May appear in the `Conditions` array field.

| Code | Name | Description |
|------|------|-------------|
| `A` | Slow Quote Offer Side | Slow quote, offer side |
| `B` | Slow Quote Bid Side | Slow quote, bid side |
| `C` | Closing | Closing quote |
| `D` | News Dissemination | News being disseminated |
| `E` | Slow Quote LRP Bid Side | Slow quote LRP, bid side |
| `F` | Slow Quote LRP Offer Side | Slow quote LRP, offer side |
| `G` | Slow Quote Bid and Offer Side | Slow quote, both sides |
| `H` | Slow Quote LRP Bid and Offer Side | Slow quote LRP, both sides |
| `I` | Order Imbalance | Order imbalance exists |
| `J` | Due to Related Security - News Dissemination | Related security news |
| `K` | Due to Related Security - News Pending | Related security news pending |
| `L` | Additional Information | Additional information available |
| `M` | Non-Firm Quote | Quote is non-firm |
| `N` | News Pending | News pending |
| `O` | Opening | Opening quote |
| `P` | Additional Information - Due to Related Security | Related security additional info |
| `Q` | Regular | Regular/normal quote |
| `R` | Rotation | Market rotation |
| `S` | Suspended Trading | Trading suspended |
| `T` | Trading Range Indication | Trading range indication |
| `U` | Slow Quote On Bid And Offer (No Firm Quote) | Slow quote, no firm quote |
| `V` | Slow Quote Set Slow List | Slow quote, on slow list |
| `W` | Slow Quote LRP Bid Side And Offer Side | Slow quote LRP, both sides |
| `X` | Closed | Market closed |
| `Y` | Slow Quote Demand Side | Slow quote, demand side |
| `Z` | Slow Quote No Reason | Slow quote, no specific reason |
| `0` | No Special Condition | No special condition |
| `1` | Manual/Slow Quote | Manual or slow quote |
| `2` | Fast Trading | Fast trading |
| `3` | Rotation | Market rotation |

**Important Notes:**
- `Q` (Regular) is the most common condition
- Conditions `A`, `B`, `G`, `H`, `U`, `V`, `W`, `Y`, `Z`, `1` indicate slow quotes
- Condition `S` indicates trading is suspended
- Condition `X` indicates market is closed

---

## Tape Identifiers

Consolidated tape identifiers for U.S. equity markets.

| Tape | Name | Securities |
|------|------|------------|
| `A` | Tape A | NYSE-listed securities |
| `B` | Tape B | NYSE Arca, BATS, regional exchange-listed securities |
| `C` | Tape C | NASDAQ-listed securities |

**Usage:** The `Tape` field in HistoricalTrade and HistoricalQuote indicates which consolidated tape the data belongs to.

---

## JSON Serialization

### Polymorphic Serialization

Event payloads use JSON polymorphic serialization with a `"kind"` discriminator property.

**JSON Type Discriminators:**

| Event Type | JSON Kind Value |
|------------|-----------------|
| HeartbeatPayload | `"heartbeat"` |
| Trade | `"trade"` |
| LOBSnapshot | `"l2"` |
| BboQuotePayload | `"bbo"` |
| OrderFlowStatistics | `"orderflow"` |
| IntegrityEvent | `"integrity"` |
| DepthIntegrityEvent | `"depth_integrity"` |
| HistoricalBar | `"historical_bar"` |
| HistoricalQuote | `"historical_quote"` |
| HistoricalTrade | `"historical_trade"` |
| HistoricalAuction | `"historical_auction"` |
| L2SnapshotPayload | `"l2payload"` |
| AggregateBarPayload | `"aggregate_bar"` |
| OptionQuote | `"option_quote"` |
| OptionTrade | `"option_trade"` |
| GreeksSnapshot | `"greeks"` |
| OptionChainSnapshot | `"option_chain"` |
| OpenInterestUpdate | `"open_interest"` |
| OrderAdd | `"order_add"` |
| OrderModify | `"order_modify"` |
| OrderCancel | `"order_cancel"` |
| OrderExecute | `"order_execute"` |
| OrderReplace | `"order_replace"` |

The list is registered on [`MarketEventPayload`](../../src/Meridian.Contracts/Domain/Events/MarketEventPayload.cs)
(mirrored in `src/Meridian.Domain/Events/MarketEventPayload.cs`).

### Serialization Settings

JSONL storage uses [`MarketDataJsonContext`](../../src/Meridian.Core/Serialization/MarketDataJsonContext.cs)
through `HighPerformanceJson` with these settings:
- `PropertyNamingPolicy`: camelCase
- `WriteIndented`: false for JSONL; the separate pretty-print options are for readable diagnostics/configuration
- `DefaultIgnoreCondition`: WhenWritingNull
- Enum fields are numbers with this context (`Trade` = `3`, `Raw` = `0`, `Buy` = `1`);
  `payload.kind` remains a string discriminator. An HTTP endpoint can use different JSON options.
- Decimal prices are JSON numbers, not quoted strings. Preserve decimal precision in downstream readers.

### Trade Event Excerpt

This excerpt omits additional envelope fields and computed properties; it illustrates the storage
types and discriminator rather than an exact serializer snapshot.

```json
{
  "timestamp": "2026-01-09T14:30:00.1234567Z",
  "symbol": "AAPL",
  "type": 3,
  "sequence": 123456789,
  "source": "ALPACA",
  "schemaVersion": 1,
  "tier": 0,
  "payload": {
    "kind": "trade",
    "timestamp": "2026-01-09T14:30:00.1234567Z",
    "symbol": "AAPL",
    "price": 185.25,
    "size": 100,
    "aggressor": 1,
    "sequenceNumber": 123456789,
    "venue": "XNAS"
  }
}
```

---

## F# Domain Types

For F# implementations, corresponding discriminated unions and types are available in:
`src/Meridian.FSharp/Domain/`

Key F# types:
- `MarketEvent` (discriminated union)
- `TradeEvent`, `QuoteEvent`, `DepthEvent`, `BarEvent` (records)
- `IntegrityEvent` with `IntegrityEventType` (discriminated union for detailed error types)

See `docs/ai/claude/CLAUDE.fsharp.md` for F# domain model details.

---

## Version History

| Version | Date | Changes |
|---------|------|---------|
| 2.1.0 | 2026-12-16 | Reviewed against code: `integrityKind` JSON name, `DepthIntegrityKind.Ok`, numeric enum samples, complete event types, discriminators and integrity codes, missing fields |
| 2.0.0 | 2026-01-09 | Added HistoricalQuote, HistoricalTrade, HistoricalAuction; comprehensive exchange codes |
| 1.5.0 | 2025-10-01 | Added OrderFlowStatistics, DepthIntegrityEvent |
| 1.0.0 | 2025-01-01 | Initial release with Trade, LOBSnapshot, BboQuote, IntegrityEvent, HistoricalBar |

---

*Reviewed against the repository on 2026-12-16*
