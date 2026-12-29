import { formatCount, formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { isMarketPair } from "./market-symbol";
import type { QuoteDataResponse, QuotesSnapshotItem } from "@/types/market-data";

// Date.parse truncates .NET timestamps to milliseconds. Compare the remaining
// ticks separately so nearby snapshots stay ordered across HTTP and SSE.
function remainingTicks(value: string): number {
  const digits = /\.(\d+)(?:Z|[+-]\d\d:\d\d)$/i.exec(value)?.[1] ?? "";
  return Number(digits.slice(3, 7).padEnd(4, "0"));
}

function compareTime(a: string, b: string): number {
  const left = Date.parse(a);
  const right = Date.parse(b);
  if (!Number.isFinite(left)) return -1;
  if (!Number.isFinite(right)) return 1;
  return left - right || remainingTicks(a) - remainingTicks(b);
}

export function isOlderSnapshot(incoming?: string, current?: string): boolean {
  if (!incoming) return Boolean(current);
  return current ? compareTime(incoming, current) < 0 : !Number.isFinite(Date.parse(incoming));
}

/** Compare the observed BBO, independently of the time an HTTP response or stream frame reached the browser. */
export function isNewerPublication(incoming: QuoteDataResponse, current: QuoteDataResponse): boolean {
  const order = compareTime(incoming.timestamp, current.timestamp)
    || (incoming.origin?.nanosecondRemainder ?? 0) - (current.origin?.nanosecondRemainder ?? 0);
  if (order !== 0) return order > 0;

  // A locally assigned counter can restart. Only the same provider's sequence
  // can order a clock tie or reopen a side that has been withdrawn.
  if (incoming.isProviderSequence && current.isProviderSequence && incoming.streamId
      && incoming.streamId === current.streamId && incoming.origin?.feed === current.origin?.feed
      && Number.isSafeInteger(incoming.sequenceNumber) && Number.isSafeInteger(current.sequenceNumber)
      && incoming.sequenceNumber > 0 && current.sequenceNumber > 0 && incoming.sequenceNumber !== current.sequenceNumber) {
    return incoming.sequenceNumber > current.sequenceNumber;
  }
  // An ambiguous clock tie cannot restore a previously withdrawn side.
  const losesBid = incoming.bidPrice <= 0 && current.bidPrice > 0;
  const losesAsk = incoming.askPrice <= 0 && current.askPrice > 0;
  return (losesBid || losesAsk) && (incoming.bidPrice <= 0 || current.bidPrice > 0)
    && (incoming.askPrice <= 0 || current.askPrice > 0);
}

/** A later capture can update the tape independently of the book only within one feed. */
export function sameQuoteFeed(left: QuoteDataResponse, right: QuoteDataResponse): boolean {
  return left.origin?.feed === right.origin?.feed
    && (!left.streamId || !right.streamId || left.streamId === right.streamId);
}

export function retainLatestQuote(incoming: QuotesSnapshotItem, prior?: QuotesSnapshotItem): QuotesSnapshotItem {
  if (!prior || prior.symbol !== incoming.symbol || !isNewerPublication(prior, incoming)) return incoming;
  if (!sameQuoteFeed(incoming, prior)) {
    return { ...prior, lastPrice: null, lastSize: null, lastTradeTimestamp: null, session: null };
  }
  // The caller has already ordered the snapshot envelopes. A correction can
  // preserve the execution time and a cancellation can expose an earlier print
  // or clear it entirely. Only the book is governed by the BBO timestamp.
  return {
    ...prior,
    lastPrice: incoming.lastPrice,
    lastSize: incoming.lastSize,
    lastTradeTimestamp: incoming.lastTradeTimestamp,
    session: incoming.session
  };
}

export function quoteFeedLabel(quote: QuoteDataResponse | null | undefined, fallback: string): string {
  return quote?.origin?.feed
    ? [quote.streamId, quote.origin.feed].filter(Boolean).join(" · ")
    : fallback;
}

export function isDelayedQuote(quote: QuoteDataResponse | null | undefined): boolean {
  const feed = quote?.origin?.feed;
  return feed === "delayed_sip" || feed?.endsWith(":delayed") === true;
}

// The legacy top-level sizes are whole units. A fractional base-asset observation
// can have a positive displayed size even when its integer projection is zero.
export function quoteSideSize(quote: QuoteDataResponse, side: "bid" | "ask"): number | null {
  const origin = quote.origin;
  if (origin?.sizesUnavailable) return null;
  const exact = side === "bid" ? origin?.exactBidSize : origin?.exactAskSize;
  if (exact != null) return Number.isFinite(exact) && exact >= 0 ? exact : null;
  if (origin?.sizeUnit === "BaseAsset" || origin?.sizeUnit === 3) return null;
  return side === "bid" ? quote.bidSize : quote.askSize;
}

export function formatMarketSize(value: number | null | undefined): string {
  if (value == null || !Number.isFinite(value)) return VALUE_STATE_LABELS.unavailable;
  if (Number.isInteger(value)) return formatCount(value);
  if (Math.abs(value) < 1e-20) return String(value);
  return formatNumber(value, { maximumFractionDigits: 20, fallback: VALUE_STATE_LABELS.unavailable });
}

/** Preserve pips and sub-cent asset prices in both the book and the tape. */
export function formatMarketPrice(value: number | null | undefined, symbol?: string): string {
  if (value == null || !Number.isFinite(value)) return VALUE_STATE_LABELS.unavailable;
  const pair = symbol && isMarketPair(symbol);
  if (pair && value !== 0 && Math.abs(value) < 1e-20) return String(value);
  // A derived change or VWAP can have a binary tail. Keep sub-pip precision
  // without printing the arithmetic noise at the end of an ordinary price.
  const precision = pair ? Math.min(20, Math.max(8, 12 - Math.floor(Math.log10(Math.abs(value) || 1)))) : 4;
  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: precision });
}

export function formatPriceSize(price: number | null | undefined, size: number | null | undefined, priceOnly = false, symbol?: string): string {
  if (!price || price <= 0) return VALUE_STATE_LABELS.unavailable;
  const priceLabel = formatMarketPrice(price, symbol);
  if (priceOnly) return priceLabel;
  const sizeLabel = formatMarketSize(size);
  if (priceLabel === VALUE_STATE_LABELS.unavailable || sizeLabel === VALUE_STATE_LABELS.unavailable) return VALUE_STATE_LABELS.unavailable;
  return `${priceLabel} x ${sizeLabel}`;
}
