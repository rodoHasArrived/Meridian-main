import { act, cleanup, render, renderHook, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { resetQuotesStreamForTests } from "@/lib/quotes-stream";
import { LiveQuotesScreen } from "@/screens/live-quotes-screen";
import {
  useLiveQuotesScreenViewModel, type LiveQuotesApi, type LiveQuotesRouteBinding
} from "@/screens/live-quotes-screen.view-model";
import type { MarketDetailSnapshot, OrderBookResponse, QuotesSnapshotItem, QuotesSnapshotResponse, TradeDataResponse } from "@/types";

const historyRenders = vi.hoisted(() => ({ count: 0 }));
vi.mock("@/components/meridian/historical-chart", () => ({
  HistoricalChartCard: ({ symbol }: { symbol: string }) => {
    historyRenders.count += 1;
    return <div>History for {symbol}</div>;
  }
}));

class FakeEventSource {
  static instances: FakeEventSource[] = [];
  readonly listeners = new Map<string, Set<(event: Event) => void>>();
  closed = false;
  readyState = 1;

  constructor(readonly url: string) {
    FakeEventSource.instances.push(this);
  }

  addEventListener(type: string, listener: (event: Event) => void) {
    this.listeners.set(type, (this.listeners.get(type) ?? new Set()).add(listener));
  }

  heartbeat() {
    act(() => {
      for (const listener of this.listeners.get("heartbeat") ?? []) {
        listener(new MessageEvent("heartbeat", { data: "{}" }));
      }
    });
  }

  push(snapshot: QuotesSnapshotResponse) {
    act(() => {
      for (const listener of this.listeners.get("quotes") ?? []) {
        listener(new MessageEvent("quotes", { data: JSON.stringify(snapshot) }));
      }
    });
  }

  fail() {
    act(() => {
      this.readyState = 2;
      for (const listener of this.listeners.get("error") ?? []) {
        listener(new Event("error"));
      }
    });
  }

  close() {
    this.closed = true;
    this.readyState = 2;
  }
}

const latestSource = () => FakeEventSource.instances.at(-1)!;
const START = new Date("2026-07-01T14:30:00.000Z");
const at = (offsetMs: number) => new Date(START.getTime() + offsetMs).toISOString();

function quoteItem(symbol: string, bid: number, offsetMs = 0): QuotesSnapshotItem {
  return {
    symbol, timestamp: at(offsetMs), bidPrice: bid, bidSize: 100, askPrice: bid + 0.1, askSize: 100,
    midPrice: bid + 0.05, spread: 0.1, lastPrice: bid, lastSize: 5, lastTradeTimestamp: at(offsetMs),
    sequenceNumber: offsetMs + 1, streamId: "S1", venue: "NYSE", session: null
  };
}

function trade(symbol: string, price: number, sequenceNumber: number): TradeDataResponse {
  return { symbol, timestamp: at(sequenceNumber), price, size: 5, aggressor: "Buy", sequenceNumber, streamId: "S1", venue: "NYSE" };
}

function book(symbol: string, bid: number, sequenceNumber: number): OrderBookResponse {
  return {
    symbol, timestamp: at(sequenceNumber), midPrice: bid + 0.05, imbalance: 0, marketState: "Normal",
    sequenceNumber, isStale: false, streamId: "S1", venue: "NYSE",
    bids: [{ side: "Bid", level: 0, price: bid, size: 100, marketMaker: null }],
    asks: [{ side: "Ask", level: 0, price: bid + 0.1, size: 100, marketMaker: null }]
  };
}

function frame(symbol: string, bid: number, options: { offsetMs?: number; bookBid?: number; tradePrice?: number; detail?: boolean } = {}): QuotesSnapshotResponse {
  const { offsetMs = 0, bookBid = bid, tradePrice = bid, detail = true } = options;
  const item = quoteItem(symbol, bid, offsetMs);
  const { lastPrice: _price, lastSize: _size, lastTradeTimestamp: _last, ...quote } = item;
  const selected: MarketDetailSnapshot = {
    symbol, timestamp: at(offsetMs),
    quote: { symbol, quote, timestamp: at(offsetMs) },
    trades: { symbol, trades: [trade(symbol, tradePrice, 1)], count: 1, timestamp: at(offsetMs) },
    orderBook: book(symbol, bookBid, 1)
  };
  return { timestamp: at(offsetMs), count: 1, quotes: [item], detail: detail ? selected : null };
}

function buildApi(): LiveQuotesApi {
  return {
    getLiveQuote: vi.fn(async (symbol: string) => frame(symbol, 90).detail!.quote),
    getLiveTrades: vi.fn(async (symbol: string) => frame(symbol, 90).detail!.trades),
    getLiveOrderbook: vi.fn(async (symbol: string) => book(symbol, 90, 1)),
    getLiveQuotesSnapshot: vi.fn(async (symbols: readonly string[] = []) => ({
      timestamp: at(-1), count: symbols.length, quotes: symbols.map((symbol) => quoteItem(symbol, 90, -1))
    })),
    submitOrder: vi.fn()
  };
}

function buildRoute(symbols = "AAPL"): LiveQuotesRouteBinding {
  const route: LiveQuotesRouteBinding = {
    routeSymbol: symbols.split(",")[0]!,
    routeSymbols: symbols,
    setRouteSymbol: (symbol) => { route.routeSymbol = symbol; },
    setRouteSymbols: (next, selected) => {
      route.routeSymbols = next.join(",");
      route.routeSymbol = selected ?? "";
    }
  };
  return route;
}

async function advance(ms: number) {
  await act(async () => { await vi.advanceTimersByTimeAsync(ms); });
}

describe("live quotes over the market stream", () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: START });
    FakeEventSource.instances = [];
    vi.stubGlobal("EventSource", FakeEventSource);
  });

  afterEach(() => {
    cleanup();
    resetQuotesStreamForTests();
    vi.useRealTimers();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("shows the quote, trades, and order book from one frame and stops polling for them", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    expect(latestSource().url).toContain("symbols=AAPL&detail=AAPL");
    expect(result.current.marketStreaming).toBe(false);
    expect(result.current.updateCadenceLabel).toBe("Refreshes every 2s unless paused.");

    latestSource().push(frame("AAPL", 101));

    expect(result.current.marketStreaming).toBe(true);
    expect(result.current.market.quoteRow?.bidPrice).toBe(101);
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(101);
    expect(result.current.market.tradeHistory[0]?.price).toBe(101);
    expect(result.current.workspace.matrixRows[0]?.bidLabel).toContain("101.00");
    expect(result.current.updateCadenceLabel).toBe("Updates as prices change unless paused.");
    expect(result.current.workspace.marketStatusBadges.find((badge) => badge.id === "updates")?.value).toBe("Live");

    const calls = vi.mocked(liveApi.getLiveOrderbook).mock.calls.length;
    for (let offsetMs = 4_000; offsetMs <= 12_000; offsetMs += 4_000) {
      await advance(4_000);
      latestSource().push(frame("AAPL", 101, { offsetMs }));
    }
    expect(liveApi.getLiveOrderbook).toHaveBeenCalledTimes(calls);
    await act(() => result.current.refreshMarketData());
    expect(liveApi.getLiveOrderbook).toHaveBeenCalledTimes(calls);
  });

  it("drops a request that answers after the first frame, and clears an earlier failure", async () => {
    const liveApi = buildApi();
    let answer!: (value: OrderBookResponse) => void;
    vi.mocked(liveApi.getLiveOrderbook).mockReturnValue(new Promise((resolve) => { answer = resolve; }));
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);

    latestSource().push(frame("AAPL", 101));
    answer(book("AAPL", 55, 1));
    await advance(0);

    expect(result.current.market.orderbook?.bids[0]?.price).toBe(101);
    expect(result.current.refreshCommand?.busy).toBe(false);
    expect(result.current.requestStatus.market.error).toBeNull();
  });

  it("resumes polling when the stream fails, keeping the last frame until an answer arrives", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101));
    const calls = vi.mocked(liveApi.getLiveOrderbook).mock.calls.length;

    latestSource().fail();
    expect(result.current.marketStreaming).toBe(false);
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(101);

    await advance(2_000);
    expect(liveApi.getLiveOrderbook).toHaveBeenCalledTimes(calls + 2);
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(90);
  });

  it("reads prices over HTTP again when frames stop while heartbeats continue", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101));
    const calls = vi.mocked(liveApi.getLiveOrderbook).mock.calls.length;
    const snapshotCalls = vi.mocked(liveApi.getLiveQuotesSnapshot).mock.calls.length;

    await advance(4_900);
    latestSource().heartbeat();
    expect(result.current.marketStreaming).toBe(true);
    expect(liveApi.getLiveOrderbook).toHaveBeenCalledTimes(calls);
    await advance(100);

    expect(latestSource().closed).toBe(false);
    expect(result.current.marketStreaming).toBe(false);
    expect(result.current.quoteStreamHealthy).toBe(false);
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(90);
    expect(result.current.workspace.marketStatusBadges.find((badge) => badge.id === "updates")?.value).toBe("2s");
    await advance(2_000);
    expect(liveApi.getLiveOrderbook).toHaveBeenCalledTimes(calls + 2);
    expect(liveApi.getLiveQuotesSnapshot).toHaveBeenCalledTimes(snapshotCalls + 2);

    latestSource().push(frame("AAPL", 103, { offsetMs: 7_000 }));
    expect(result.current.marketStreaming).toBe(true);
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(103);
  });

  it("keeps polling the panels when a host streams quotes without detail", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101, { detail: false }));
    const calls = vi.mocked(liveApi.getLiveOrderbook).mock.calls.length;

    await advance(4_000);

    expect(result.current.quoteStreamHealthy).toBe(true);
    expect(result.current.marketStreaming).toBe(false);
    expect(liveApi.getLiveOrderbook).toHaveBeenCalledTimes(calls + 2);
  });

  it("moves the stream to a newly selected symbol and never shows the previous one's data", async () => {
    const liveApi = buildApi();
    vi.mocked(liveApi.getLiveQuote).mockReturnValue(new Promise(() => {}));
    vi.mocked(liveApi.getLiveTrades).mockReturnValue(new Promise(() => {}));
    vi.mocked(liveApi.getLiveOrderbook).mockReturnValue(new Promise(() => {}));
    const route = buildRoute("AAPL,MSFT");
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    const first = latestSource();
    first.push(frame("AAPL", 101));

    act(() => result.current.workspace.selectSymbol("MSFT"));

    expect(first.closed).toBe(true);
    expect(latestSource().url).toContain("detail=MSFT");
    expect(result.current.market.orderbook).toBeNull();
    expect(result.current.marketStreaming).toBe(false);

    latestSource().push(frame("MSFT", 402));
    expect(result.current.market.quoteRow?.symbol).toBe("MSFT");
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(402);
  });

  it("refills the panels when the same symbol is looked up again in a quiet market", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101));

    act(() => result.current.submitLookup({ preventDefault: () => {} } as never));

    expect(result.current.market.orderbook?.bids[0]?.price).toBe(101);
    expect(result.current.market.quoteRow?.bidPrice).toBe(101);
  });

  it("freezes the streamed panels while paused", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101));
    const source = latestSource();

    act(() => result.current.workspace.togglePaused());
    source.push(frame("AAPL", 105, { offsetMs: 10 }));
    await advance(5_000);

    expect(source.closed).toBe(true);
    expect(result.current.market.orderbook?.bids[0]?.price).toBe(101);
    expect(result.current.market.quoteRow?.bidPrice).toBe(101);
    expect(result.current.marketStreaming).toBe(false);
    expect(result.current.marketUpdatedAt).toBe(START.toISOString());
  });

  it("marks a quote stale in a quiet market even though no frame arrives", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101));
    expect(result.current.workspace.matrixRows[0]?.stateLabel).toBe("Live");

    await advance(8_000);

    expect(result.current.workspace.matrixRows[0]?.stateLabel).toBe("Stale");
    expect(result.current.workspace.matrixRows[0]?.quoteAgeLabel).toBe("8s ago");
  });

  it("keeps the identity of every panel whose data did not change", async () => {
    const liveApi = buildApi();
    const route = buildRoute();
    const { result } = renderHook(() => useLiveQuotesScreenViewModel(liveApi, route));
    await advance(0);
    latestSource().push(frame("AAPL", 101));
    const before = result.current;

    latestSource().push(frame("AAPL", 101.5, { offsetMs: 10, bookBid: 101, tradePrice: 101 }));
    expect(result.current.panels.quote).not.toBe(before.panels.quote);
    expect(result.current.panels.depth).toBe(before.panels.depth);
    expect(result.current.panels.trades).toBe(before.panels.trades);
    expect(result.current.workspace.commands).toBe(before.workspace.commands);
    expect(result.current.quickTrade).toBe(before.quickTrade);

    const afterQuote = result.current;
    latestSource().push(frame("AAPL", 101.5, { offsetMs: 10, bookBid: 101.4, tradePrice: 101 }));
    expect(result.current.panels.quote).toBe(afterQuote.panels.quote);
    expect(result.current.panels.depth).not.toBe(afterQuote.panels.depth);
    expect(result.current.panels.trades).toBe(afterQuote.panels.trades);
  });

  it("redraws the changed panels without redrawing the historical chart", async () => {
    const liveApi = buildApi();
    vi.spyOn(api, "getLiveQuote").mockImplementation(liveApi.getLiveQuote);
    vi.spyOn(api, "getLiveTrades").mockImplementation((symbol) => liveApi.getLiveTrades(symbol, 10));
    vi.spyOn(api, "getLiveOrderbook").mockImplementation((symbol) => liveApi.getLiveOrderbook(symbol, 10));
    vi.spyOn(api, "getLiveQuotesSnapshot").mockImplementation(liveApi.getLiveQuotesSnapshot);
    render(<MemoryRouter initialEntries={["/data/quotes?symbol=AAPL"]}><LiveQuotesScreen fundAccountId={null} /></MemoryRouter>);
    await advance(0);
    latestSource().push(frame("AAPL", 101));
    const drawn = historyRenders.count;

    latestSource().push(frame("AAPL", 102, { offsetMs: 10 }));

    const chip = screen.getByLabelText(/^Market panels is streaming live\. Last update/);
    await advance(3_000);
    expect(chip).toHaveTextContent("Market panels: Live · 3s ago");
    expect(screen.getAllByRole("button", { name: /Sell AAPL at 102\.00/ })).not.toHaveLength(0);
    expect(historyRenders.count).toBe(drawn);
  });
});
