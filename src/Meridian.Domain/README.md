---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DOMAIN
path: src/Meridian.Domain
status: active
owner_lane: Data Confidence and Validation
last_reviewed: 2026-11-20
---

# src/Meridian.Domain

`OptionDataCollector` keys contracts by exact strike, native option symbol and complete declared
terms, so sub-cent strikes, different roots, multipliers and exercise styles cannot overwrite one
another. Chain cache reads require the retained requested strike range; a narrow collection cannot
answer a wider or unbounded read. Original source observations, receipt evidence and optional
missing values remain attached to collected payloads and published events.
For the same declared source/feed, source timestamps (including native nanoseconds) order the
latest quote cache. Later receipt of an older or conflicting equal-time quote does not replace it;
the original event is still published. Different feeds are not treated as time-comparable.
When the BBO and its source time are unchanged, newer or newly established source-dated underlying,
trade or open-interest evidence may replace the whole observation only when comparable evidence does not
regress or conflict. Untimed Greeks keep their unknown source time; receipt alone never orders a
refresh. Confirmed-empty acquisition removes only its unchanged, matching-range chain cache entry.

`CanonicalStatementRow` retains optional `RelatedTransactionId`, `SecurityId`, `ReceiptAllocations`,
`ObligationKey` and `ProjectedCashFlowId` alongside the original row identity. These fields carry
source reversal/allocation evidence through canonical import and integrity checks; they do not
authorize a payment or journal. Each new field omits null from JSON, preserving existing retained
canonical-row/checkpoint hashes when metadata was absent. Missing historical links remain unknown,
and consumers must not reconstruct them from a mutable normalized sidecar. See
[book receipt operations](../../docs/operators/book-receipt-queue.md).

Statement requests and canonical imports retain optional executed mapping fingerprints. Null is omitted from JSON to preserve legacy checkpoint hashes; absent evidence is unknown, never agreement with a current mapping catalog.
Converting a broker import request into a statement run retains that same executed mapping proof
alongside the raw and canonical artifact identities.


## Purpose

Domain contains market-data collectors, domain events, models, reconciliation concepts, and telemetry primitives used by higher-level workflows.

## Layer responsibility

This layer owns domain concepts without depending on application orchestration, infrastructure adapters, or UI surfaces.

## Key folders and files

- `Collectors/` - market data and ingestion collectors.
- `Events/` - domain event shapes and event-flow contracts, including the quarantine sink port
  used by canonicalization and pipeline dead-letter retention.
- `Models/` - core domain models.
- `Reconciliation/` and `Telemetry/` - domain-level reconciliation and observability types,
  including durable reconciliation cases with owner, SLA, comments, attachments, disposition,
  aging, and break-explanation metadata.

## Important workflows

`AggregateRevision.Current` selects one observation per provider, feed, symbol and window at a
specified receipt cutoff. `TradeLifecycle` resolves native amendment chains without changing the
original print. The active Alpaca session indexes executions in timestamp and arrival order,
updates volume and notional by the effective difference, and retains unmatched changes for a later
original. `QuoteCollector` accepts one-sided and empty replacements. An older quote from a delayed
backup cannot undo a newer withdrawal.
`TradeMarkProjection.Defer` blocks the affected trade identity on refused execution admission.
It records no new effective price and permits the same amendment to be admitted on retry.

Use this module for domain behavior that should remain stable across providers, storage, execution, and UI projections.

## API contract notes

- Statement reconciliation domain models include typed normalized positions, cash balances, transactions, security references, and source-row references. Each normalized entity carries `StatementRunId`, `SourceRowNumber`, `SourceRowHash`, and `RawSnapshot` traceability fields so downstream reconciliation evidence can be tied back to the raw statement line.
- Statement import identity retains the raw source SHA-256 separately from the canonical parse
  artifact SHA-256. Duplicate keys bind both identities when they differ, so normalized artifacts
  cannot replace or obscure the operator-supplied source evidence. Compatible-key lookup retains
  canonical-only duplicate identities created before this split while new runs use the hardened
  raw-plus-canonical identity.
- `IEventQuarantineSink` is the domain event-flow port for retaining market events that require
  quarantine or dead-letter review. Application supplies the concrete dead-letter implementation;
  Data Integration can depend on the port while keeping canonicalization free of Application
  storage dependencies.
- Trade and quote collectors preserve the provider timestamp on the payload and exchange-time
  field while stamping separate wall-clock and monotonic receive times on emitted trade and quote events.
- `MarketTradeUpdate.SequenceStreamId` can define a provider's continuity domain separately from
  the published trade `StreamId` and venue. The trade collector uses that explicit key for sequence
  and rolling order-flow state, excluding venue so per-ticker provider sequences are compared across
  execution venues without discarding trade-ID or venue provenance from emitted events.
  `SequenceSessionDate` scopes a provider-reset stream to its market session date; adapters own the
  timezone conversion rather than letting the collector mistake UTC midnight for a session boundary.
- `MarketDepthCollector` marks a symbol's book stale on any depth integrity failure and rejects
  later updates until `ResetSymbolStream`. It raises `IntegrityDetected` for the first failure and
  for every update rejected while stale, so a recovery policy can re-request depth; a throwing
  handler is swallowed so ingestion continues. Recent-trade limits of zero or less return empty.
- When a trade arrives without an aggressor side, `TradeDataCollector` infers it only from a quote
  sent by the same provider (`IQuoteStateStore.TryGetFromSource`) and stamped at or before the
  trade, within the 250 ms freshness window; otherwise the side stays Unknown. `QuoteCollector`
  keeps each symbol's latest quote together with the provider that sent it.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DOMAIN -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W10-RECON-004` | Operator-taught match rules with promotion gate |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DOMAIN -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
```

## Change rules

Domain code must not reference Application or Infrastructure. Shared DTOs that cross project boundaries belong in `src/Meridian.Contracts`.

## Related docs

- `docs/architecture/module-map.md`
- `docs/source/generated/source-roadmap-traceability.md`
