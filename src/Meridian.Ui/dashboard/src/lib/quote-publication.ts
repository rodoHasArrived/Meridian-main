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
  const order = compareTime(incoming.timestamp, current.timestamp);
  if (order !== 0) return order > 0;

  if (incoming.streamId && incoming.streamId === current.streamId && incoming.origin?.feed === current.origin?.feed
      && incoming.sequenceNumber > 0 && current.sequenceNumber > 0 && incoming.sequenceNumber !== current.sequenceNumber) {
    return incoming.sequenceNumber > current.sequenceNumber;
  }
  // An ambiguous clock tie cannot restore a previously withdrawn side.
  const losesBid = incoming.bidPrice <= 0 && current.bidPrice > 0;
  const losesAsk = incoming.askPrice <= 0 && current.askPrice > 0;
  return (losesBid || losesAsk) && (incoming.bidPrice <= 0 || current.bidPrice > 0)
    && (incoming.askPrice <= 0 || current.askPrice > 0);
}

export function retainLatestQuote(incoming: QuotesSnapshotItem, prior?: QuotesSnapshotItem): QuotesSnapshotItem {
  if (!prior || prior.symbol !== incoming.symbol || !isNewerPublication(prior, incoming)) return incoming;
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
