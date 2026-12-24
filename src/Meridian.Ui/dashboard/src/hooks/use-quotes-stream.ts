import { useEffect, useMemo, useState } from "react";
import { QUOTES_FRAME_CURRENT_MS, subscribeQuotesStream } from "@/lib/quotes-stream";
import type { QuotesSnapshotResponse } from "@/types";

export interface QuotesStreamState {
  snapshot: QuotesSnapshotResponse | null;
  /** True while the SSE channel is delivering; consumers suspend polling then. */
  healthy: boolean;
  /**
   * True while healthy and the last frame is recent enough to vouch for the prices on screen. An open
   * connection that stops sending frames turns this false long before `healthy`.
   */
  framesCurrent: boolean;
  /** When the last frame reached this window (epoch ms). */
  receivedAt: number | null;
}

const CLOSED: QuotesStreamFeed = { snapshot: null, healthy: false, receivedAt: null };
type QuotesStreamFeed = Omit<QuotesStreamState, "framesCurrent">;

/**
 * React binding for the shared workstation quote stream. Pass the subscribed
 * symbols; an empty list keeps the stream closed and `healthy` false so the
 * caller's polling fallback stays in charge. `detailSymbol` asks for that symbol's
 * trades and order book in the same snapshots; a snapshot without `detail` (an
 * older host, or a companion pane) leaves the caller to poll for them.
 */
export function useQuotesStream(symbols: readonly string[], detailSymbol: string | null = null): QuotesStreamState {
  const symbolsKey = useMemo(
    () => [...new Set(symbols.map((symbol) => symbol.trim().toUpperCase()).filter(Boolean))].sort().join(","),
    [symbols]
  );
  const [state, setState] = useState<QuotesStreamFeed>(CLOSED);
  const [expiredAt, setExpiredAt] = useState<number | null>(null);

  useEffect(() => {
    if (!symbolsKey) {
      setState(CLOSED);
      return;
    }

    const unsubscribe = subscribeQuotesStream(symbolsKey.split(","), {
      onSnapshot: (snapshot, receivedAt) => setState((current) => ({ ...current, snapshot, receivedAt })),
      onHealthChange: (healthy) => setState((current) => (current.healthy === healthy ? current : { ...current, healthy }))
    }, detailSymbol);

    return () => {
      unsubscribe();
      setState(CLOSED);
    };
  }, [detailSymbol, symbolsKey]);

  const { receivedAt } = state;
  useEffect(() => {
    if (receivedAt === null) {
      return;
    }
    const timer = window.setTimeout(
      () => setExpiredAt(receivedAt),
      Math.max(0, receivedAt + QUOTES_FRAME_CURRENT_MS - Date.now())
    );
    return () => window.clearTimeout(timer);
  }, [receivedAt]);

  return { ...state, framesCurrent: state.healthy && receivedAt !== null && receivedAt !== expiredAt };
}
