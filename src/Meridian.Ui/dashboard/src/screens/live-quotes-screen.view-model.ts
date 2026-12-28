import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { formatRelativeTime, pluralizeCount } from "@/lib/format";
import type { ChartEvidence } from "@/components/charts/chart-evidence";
import { useQuotesStream } from "@/hooks/use-quotes-stream";
import { useReuseUnchanged } from "@/hooks/use-reuse-unchanged";
import { useVisibleInterval } from "@/hooks/use-visible-interval";
import { isMarketPair } from "@/lib/market-symbol";
import { isDelayedQuote, isOlderSnapshot, quoteFeedLabel, quoteSideSize, retainLatestQuote, sameQuoteFeed } from "@/lib/quote-publication";
import { useRequestLifecycle, type RequestLifecycleStatus } from "@/hooks/use-request-lifecycle";
import type { ApiRequestOptions } from "@/lib/api";
import { useQuickTradeTicket, type QuickTradeTicketViewModel } from "./live-quotes-screen.quick-trade";
import type { QuickTradePreviewOrder } from "./live-quotes-screen.quick-trade-preview";
import {
  formatMarketPrice, formatMarketSize,
  formatPriceSize, LIVE_QUOTES_EMPTY_VALUE, quoteVenue,
  type LiveQuotesBboPanelViewModel, type LiveQuotesMetricRowViewModel
} from "./live-quotes-screen.bbo";
import {
  buildLiveQuotesDepthSection, buildLiveQuotesQuoteSection, buildLiveQuotesTradesSection,
  buildPanelState, composeLiveQuotesMarketViewModel, formatChange, formatChangePct, tradeCaptureTime,
  type LiveQuotesDepthSection, type LiveQuotesQuoteSection, type LiveQuotesTradesSection
} from "./live-quotes-screen.market";
import type {
  OrderBookResponse,
  OrderResult,
  OrderSubmitRequest,
  QuotesResponse,
  QuotesSnapshotItem,
  QuotesSnapshotResponse,
  TradeDataResponse,
  TradesResponse
} from "@/types";

export * from "./live-quotes-screen.quick-trade";
export {
  buildLiveQuotesMarketViewModel, buildLiveQuotesSessionStatsViewModel, buildPriceSparklineViewModel,
  computeIntradayMetrics, formatMarketTime,
  type LiveQuotesDepthSection, type LiveQuotesQuoteSection, type LiveQuotesTradesSection
} from "./live-quotes-screen.market";
export {
  formatMarketPrice, formatMarketSize, LIVE_QUOTES_EMPTY_VALUE,
  type LiveQuotesBboPanelViewModel, type LiveQuotesMetricRowViewModel
} from "./live-quotes-screen.bbo";

export const LIVE_QUOTES_POLL_INTERVAL_MS = 2000;
export const LIVE_QUOTES_FRESHNESS_BUDGET_MS = 2 * LIVE_QUOTES_POLL_INTERVAL_MS;
export const LIVE_QUOTES_TRADE_HISTORY_LIMIT = 200;
export const LIVE_QUOTES_TRADE_TABLE_LIMIT = 25;
export const LIVE_QUOTES_DEFAULT_SYMBOL_SET = ["AAPL", "MSFT", "SPY", "QQQ"];
export const LIVE_QUOTES_PINNED_SET_STORAGE_KEY = "meridian.liveMarketData.pinnedSymbolSet.v1";
export const LIVE_QUOTES_MAX_SYMBOL_SET_SIZE = 24;

export interface LiveQuotesLoadState<T> {
  data: T | null;
  error: string | null;
}

export interface LiveQuotesRequestStatusModel {
  market: RequestLifecycleStatus;
  snapshot: RequestLifecycleStatus;
  orderSubmission: RequestLifecycleStatus;
}

export interface LiveQuoteSymbolLookupCommandViewModel {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
}

export interface LiveQuoteSymbolLookupStatusViewModel {
  id: string;
  role: "status" | "alert";
  message: string;
  toneClass: string;
}

export interface LiveQuoteSymbolLookupViewModel {
  inputId: string;
  statusId: string;
  formLabel: string;
  inputLabel: string;
  inputPlaceholder: string;
  normalizedSymbol: string;
  inputInvalid: boolean;
  command: LiveQuoteSymbolLookupCommandViewModel;
  status: LiveQuoteSymbolLookupStatusViewModel;
}

export type LiveQuotesPanelStatus = "loading" | "error" | "empty" | "ready" | "warning";

export interface LiveQuotesPanelState {
  status: LiveQuotesPanelStatus;
  message: string | null;
  role: "status" | "alert";
  toneClass: string;
  showData: boolean;
}

export interface IntradayMetrics {
  count: number;
  open: number | null;
  last: number | null;
  high: number | null;
  low: number | null;
  vwap: number | null;
  volume: number;
  change: number | null;
  changePct: number | null;
  windowStart: string | null;
  windowEnd: string | null;
  series: { ts: number; price: number; trade: TradeDataResponse }[];
}

export interface LiveQuotesDepthLevelViewModel {
  id: string;
  side: "bid" | "ask";
  sideLabel: string;
  level: number;
  price: number;
  priceLabel: string;
  sizeLabel: string;
  barWidth: string;
  seedLabel: string;
  selectLabel: string;
  detailPanelId: string;
  expanded: boolean;
  tone: "positive" | "negative";
}

export interface LiveQuotesDepthLadderViewModel {
  bids: LiveQuotesDepthLevelViewModel[];
  asks: LiveQuotesDepthLevelViewModel[];
  selectedLevelId: string | null;
  selectedDetail: LiveQuotesDepthLevelDetailViewModel | null;
  selectLevel: (id: string) => void;
  detailPanelId: string;
  detailEmptyTitle: string;
  detailEmptyText: string;
  tableLabel: string;
  caption: string;
}

export interface LiveQuotesDepthLevelDetailField {
  label: string;
  value: string;
}

export interface LiveQuotesDepthLevelDetailViewModel {
  id: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusBadgeVariant: "success" | "warning";
  ariaLabel: string;
  fields: LiveQuotesDepthLevelDetailField[];
}

export interface LiveQuotesTradeRowViewModel {
  id: string;
  timeLabel: string;
  priceLabel: string;
  sizeLabel: string;
  aggressorLabel: string;
  aggressorTone: "positive" | "negative" | "muted";
  venueLabel: string;
  detailPanelId: string;
  expanded: boolean;
  ariaLabel: string;
  selectAriaLabel: string;
}

export interface LiveQuotesTradeDetailField {
  label: string;
  value: string;
}

export interface LiveQuotesTradeDetailViewModel {
  id: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusBadgeVariant: "outline" | "success" | "warning";
  ariaLabel: string;
  fields: LiveQuotesTradeDetailField[];
}

export interface LiveQuotesSessionStatCellViewModel {
  id: string;
  label: string;
  value: string;
}

export interface LiveQuotesSessionStatsViewModel {
  id: string;
  ariaLabel: string;
  descriptionId: string;
  description: string;
  periodLabel: string;
  dateLabel: string;
  changeLabel: string;
  changeAriaLabel: string;
  changeTone: "positive" | "negative" | "default";
  stats: LiveQuotesSessionStatCellViewModel[];
}

export interface LiveQuotesPriceChartViewModel {
  title: string;
  description: string;
  lastPriceLabel: string;
  changeLabel: string;
  changeTone: "positive" | "negative" | "default";
  strokeTone: "positive" | "negative" | "default";
  strokeToken: string;
  statusMessage: string | null;
  statusRole: "status" | "alert";
  stats: LiveQuotesMetricRowViewModel[];
  ariaLabel: string;
  sparkline: LiveQuotesSparklineViewModel | null;
}

export interface LiveQuotesSparklinePointViewModel {
  x: string;
  y: string;
}

export interface LiveQuotesSparklineViewModel {
  viewBox: string;
  points: string;
  areaPath: string;
  lastPoint: LiveQuotesSparklinePointViewModel;
  guideStartX: string;
  guideEndX: string;
  highGuideY: string;
  lowGuideY: string;
  labelX: string;
  highLabelY: string;
  lowLabelY: string;
  highLabel: string;
  lowLabel: string;
  strokeToken: string;
  ariaLabel: string;
  observations: (LiveQuotesSparklinePointViewModel & ChartEvidence)[];
  latestIndex: number;
}

export interface LiveQuotesMarketDataViewModel {
  activeSymbol: string | null;
  quoteRow: QuotesResponse["quote"] | null;
  preferPolledQuote?: boolean;
  tradeHistoryAt?: string;
  orderbook: OrderBookResponse | null;
  tradeHistory: TradeDataResponse[];
  tradeRows: TradeDataResponse[];
  tradeDisplayRows: LiveQuotesTradeRowViewModel[];
  selectedTradeId: string | null;
  selectedTradeDetail: LiveQuotesTradeDetailViewModel | null;
  selectTrade: (id: string) => void;
  intraday: IntradayMetrics;
  bboPanels: LiveQuotesBboPanelViewModel[];
  quoteMetrics: LiveQuotesMetricRowViewModel[];
  depthLadder: LiveQuotesDepthLadderViewModel;
  priceChart: LiveQuotesPriceChartViewModel;
  sessionStats: LiveQuotesSessionStatsViewModel | null;
  tradesTableLabel: string;
  tradesTableCaption: string;
  tradesDetailPanelId: string;
  tradesDetailEmptyTitle: string;
  tradesDetailEmptyText: string;
  venueLabel: string | null;
  stale: boolean;
  lastUpdateLabel: string;
  quoteState: LiveQuotesPanelState;
  orderbookState: LiveQuotesPanelState;
  tradesState: LiveQuotesPanelState;
  orderbookDescription: string;
  tradesDescription: string;
}

export type LiveMarketDataCommandId =
  | "add-symbol"
  | "remove-symbol"
  | "pin-set"
  | "open-order-book"
  | "open-replay"
  | "open-ticket"
  | "pause-updates"
  | "reset-layout";

export interface LiveMarketDataCommandViewModel {
  id: LiveMarketDataCommandId;
  label: string;
  ariaLabel: string;
  href: string | null;
  disabled: boolean;
  disabledReason: string | null;
  pressed?: boolean;
}

export interface LiveMarketDataMarketStatusBadgeViewModel {
  id: string;
  label: string;
  value: string;
  tone: "success" | "warning" | "danger" | "default";
  ariaLabel: string;
}

export interface LiveQuoteMatrixRowViewModel {
  id: string;
  symbol: string;
  bidLabel: string;
  askLabel: string;
  lastLabel: string;
  spreadLabel: string;
  venueLabel: string;
  sequenceLabel: string;
  providerLabel: string;
  quoteAgeLabel: string;
  tickRateLabel: string;
  stateLabel: string;
  stateTone: "success" | "warning" | "danger" | "default";
  selected: boolean;
  ariaLabel: string;
  selectAriaLabel: string;
}

export interface LiveMarketDataDetailViewModel {
  ariaLabel: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusTone: "success" | "warning" | "danger" | "default";
  fields: LiveQuotesMetricRowViewModel[];
}

export interface LiveMarketDataDiagnosticsViewModel {
  statusLabel: string;
  statusTone: "success" | "warning" | "danger" | "default";
  summary: string;
  providerLatencyLabel: string;
  throughputLabel: string;
  connectionQualityLabel: string;
  tickHealthLabel: string;
  items: LiveQuotesMetricRowViewModel[];
}

export interface LiveMarketDataWorkspaceViewModel {
  title: string;
  description: string;
  symbolSet: string[];
  symbolSetLabel: string;
  /** False until the operator adds a symbol; the screen then shows one empty state, not several. */
  hasSymbols: boolean;
  selectedSymbol: string | null;
  selectedSymbolSummary: string;
  matrixRows: LiveQuoteMatrixRowViewModel[];
  selectedDetail: LiveMarketDataDetailViewModel;
  diagnostics: LiveMarketDataDiagnosticsViewModel;
  marketStatusBadges: LiveMarketDataMarketStatusBadgeViewModel[];
  commands: Record<LiveMarketDataCommandId, LiveMarketDataCommandViewModel>;
  matrixTableLabel: string;
  matrixEmptyText: string;
  snapshotState: LiveQuotesPanelState;
  paused: boolean;
  selectSymbol: (symbol: string) => void;
  removeSelectedSymbol: () => void;
  loadStarterSet: () => void;
  pinSymbolSet: () => void;
  togglePaused: () => void;
}

export interface LiveQuotesApi {
  getLiveQuote: (symbol: string, options?: ApiRequestOptions) => Promise<QuotesResponse>;
  getLiveTrades: (symbol: string, limit: number, options?: ApiRequestOptions) => Promise<TradesResponse>;
  getLiveOrderbook: (symbol: string, depth: number, options?: ApiRequestOptions) => Promise<OrderBookResponse>;
  getLiveQuotesSnapshot: (symbols?: readonly string[], options?: ApiRequestOptions) => Promise<QuotesSnapshotResponse>;
  submitOrder: (request: OrderSubmitRequest) => Promise<OrderResult>;
  /** The execution preview endpoint; the quick ticket can be acknowledged only against its result. */
  previewOrder?: QuickTradePreviewOrder;
  /** The operating fund account the quick ticket submits under; null refuses submission. */
  fundAccountId?: string | null;
  /**
   * The operator's watchlist. When the route names no symbols and nothing is pinned, the quote
   * list starts from it (before the starter set), and a later edit by the operator always wins.
   */
  getWatchlistSymbols?: (options?: ApiRequestOptions) => Promise<ReadonlyArray<{ symbol: string; status?: string }>>;
}

export interface LiveQuotesRouteBinding {
  routeSymbol: string;
  routeSymbols?: string;
  setRouteSymbol: (symbol: string) => void;
  setRouteSymbols?: (symbols: readonly string[], selectedSymbol: string | null) => void;
}

export interface LiveQuotesScreenViewModel {
  symbolInput: string;
  setSymbolInput: (value: string) => void;
  activeSymbol: string | null;
  lookup: LiveQuoteSymbolLookupViewModel;
  workspace: LiveMarketDataWorkspaceViewModel;
  market: LiveQuotesMarketDataViewModel;
  /** The same market data by panel; each keeps its identity until its own data changes. */
  panels: { quote: LiveQuotesQuoteSection; depth: LiveQuotesDepthSection; trades: LiveQuotesTradesSection };
  quickTrade: QuickTradeTicketViewModel;
  refreshCommand: LiveQuoteRefreshCommandViewModel | null;
  updateCadenceLabel: string;
  submitLookup: (event: FormEvent<HTMLFormElement>) => void;
  refreshMarketData: () => Promise<void>;
  requestStatus: LiveQuotesRequestStatusModel;
  quoteStreamHealthy: boolean;
  /** True while the stream carries the selected symbol's quote, trades, and order book together. */
  marketStreaming: boolean;
  /** When the market panels last took data, streamed or polled. */
  marketUpdatedAt: string | null;
}

export interface LiveQuoteRefreshCommandViewModel {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
}


export function useLiveQuotesScreenViewModel(
  api: LiveQuotesApi,
  route: LiveQuotesRouteBinding
): LiveQuotesScreenViewModel {
  const initialSymbolSet = initialLiveMarketDataSymbolSet(route.routeSymbols, route.routeSymbol);
  const initialSymbol = normalizeLiveQuoteSymbol(route.routeSymbol) || (initialSymbolSet[0] ?? "");
  const [symbolInput, setSymbolInputState] = useState(initialSymbolSet.join(", "));
  const [symbolSet, setSymbolSet] = useState<string[]>(initialSymbolSet);
  const [activeSymbol, setActiveSymbol] = useState<string | null>(initialSymbol || null);
  const [submittedEmptySymbol, setSubmittedEmptySymbol] = useState(false);
  const [quote, setQuote] = useState<LiveQuotesLoadState<QuotesResponse>>({ data: null, error: null });
  const [trades, setTrades] = useState<LiveQuotesLoadState<TradesResponse>>({ data: null, error: null });
  const [orderbook, setOrderbook] = useState<LiveQuotesLoadState<OrderBookResponse>>({ data: null, error: null });
  const [snapshot, setSnapshot] = useState<LiveQuotesLoadState<QuotesSnapshotResponse>>({ data: null, error: null });
  const [selectedTradeId, setSelectedTradeId] = useState<string | null>(null);
  const [selectedDepthLevelId, setSelectedDepthLevelId] = useState<string | null>(null);
  const [refreshing, setRefreshing] = useState(false);
  const [refreshingSnapshot, setRefreshingSnapshot] = useState(false);
  const [paused, setPaused] = useState(false);
  const streamSymbols = useMemo(() => (paused ? [] : symbolSet), [paused, symbolSet]);
  const quotesStream = useQuotesStream(streamSymbols, activeSymbol);
  const streamedDetail = quotesStream.framesCurrent && quotesStream.snapshot?.detail?.symbol === activeSymbol
    ? quotesStream.snapshot.detail
    : null;
  const marketStreaming = streamedDetail !== null && !paused;
  // Kept in state so the time survives a pause or a lost stream, like the panels themselves.
  const [marketStreamedAt, setMarketStreamedAt] = useState<string | null>(null);
  useEffect(() => {
    if (marketStreaming && quotesStream.receivedAt !== null) {
      setMarketStreamedAt(new Date(quotesStream.receivedAt).toISOString());
    }
  }, [marketStreaming, quotesStream.receivedAt]);
  // Operator intent gates automatic retries: a scheduled retry must never
  // refresh a paused tape or a symbol that is no longer subscribed. The retry
  // timer fires outside the render cycle, so it reads intent through refs.
  const pausedRef = useRef(paused);
  const activeSymbolRef = useRef<string | null>(activeSymbol);
  const symbolSetRef = useRef<readonly string[]>(symbolSet);
  const fetchMarketDataRef = useRef<(symbol: string, options?: { attempt?: number }) => Promise<void>>(async () => {});
  const lastMarketSymbolRef = useRef<string | null>(null);
  const marketLifecycle = useRequestLifecycle({
    operation: "live quote market panels",
    runningMessage: "Refreshing live quote, trade, and order-book panels.",
    successMessage: "Live market panels refreshed.",
    failureMessage: "Live market refresh failed.",
    staleMessage: "Older live market response discarded.",
    maxRetries: 2,
    onRetry: ({ attempt }) => {
      const symbol = lastMarketSymbolRef.current;
      if (!pausedRef.current && symbol && symbol === activeSymbolRef.current) {
        void fetchMarketDataRef.current(symbol, { attempt });
      }
    }
  });
  const fetchSnapshotDataRef = useRef<(symbols: readonly string[], options?: { attempt?: number }) => Promise<void>>(async () => {});
  const lastSnapshotSymbolsRef = useRef<readonly string[] | null>(null);
  const snapshotLifecycle = useRequestLifecycle({
    operation: "live quote matrix",
    runningMessage: "Refreshing live quote matrix.",
    successMessage: "Live quote matrix refreshed.",
    failureMessage: "Live quote matrix refresh failed.",
    staleMessage: "Older live quote matrix response discarded.",
    maxRetries: 2,
    onRetry: ({ attempt }) => {
      const symbols = lastSnapshotSymbolsRef.current;
      const subscribed = normalizeLiveQuoteSymbols(symbolSetRef.current.join(","));
      if (
        !pausedRef.current &&
        symbols &&
        symbols.length > 0 &&
        symbols.join(",") === subscribed.join(",")
      ) {
        void fetchSnapshotDataRef.current(symbols, { attempt });
      }
    }
  });
  const quickTradeApi = useMemo(
    () => ({ submitOrder: api.submitOrder, previewOrder: api.previewOrder }),
    [api.previewOrder, api.submitOrder]
  );
  const quickTrade = useQuickTradeTicket(activeSymbol, quickTradeApi, api.fundAccountId ?? null);

  const resetMarketState = useCallback(() => {
    setQuote({ data: null, error: null });
    setTrades({ data: null, error: null });
    setOrderbook({ data: null, error: null });
    setMarketStreamedAt(null);
  }, []);

  const resetTicket = quickTrade.resetTicket;
  const resetSelectedPanels = useCallback(() => {
    resetTicket();
    setSelectedTradeId(null);
    setSelectedDepthLevelId(null);
  }, [resetTicket]);

  const fetchMarketData = useCallback(async (symbol: string, options: { attempt?: number } = {}) => {
    const requestedSymbol = normalizeLiveQuoteSymbol(symbol);
    if (!requestedSymbol) {
      return;
    }

    lastMarketSymbolRef.current = requestedSymbol;
    const token = marketLifecycle.start({
      runningMessage: `Refreshing live market panels for ${requestedSymbol}.`,
      attempt: options.attempt
    });
    if (!token) {
      return;
    }

    const requestOptions = { signal: token.signal };
    token.safeSetState(setRefreshing, true);

    try {
      const [quoteResult, tradesResult, orderbookResult] = await Promise.allSettled([
        api.getLiveQuote(requestedSymbol, requestOptions),
        api.getLiveTrades(requestedSymbol, LIVE_QUOTES_TRADE_HISTORY_LIMIT, requestOptions),
        api.getLiveOrderbook(requestedSymbol, 10, requestOptions)
      ]);

      if (!token.isCurrent()) {
        marketLifecycle.markStale(token.version);
        return;
      }

      token.safeSetState(setQuote, (current) => mergeLiveQuotesLoadState(quoteResult, current, "Failed to load quote"));
      token.safeSetState(setTrades, (current) => mergeLiveQuotesLoadState(tradesResult, current, "Failed to load trades"));
      token.safeSetState(setOrderbook, (current) => mergeLiveQuotesLoadState(orderbookResult, current, "Failed to load order book"));
      const hasFailure = [quoteResult, tradesResult, orderbookResult].some((result) => result.status === "rejected");
      if (hasFailure) {
        const failure = [quoteResult, tradesResult, orderbookResult].find((result) => result.status === "rejected");
        marketLifecycle.fail(token, failure?.status === "rejected" ? failure.reason : null, { fallback: "Live market refresh failed." });
      } else {
        marketLifecycle.succeed(token);
      }
    } finally {
      if (token.isCurrent()) {
        token.safeSetState(setRefreshing, false);
      }
      marketLifecycle.finish(token);
    }
  }, [api.getLiveOrderbook, api.getLiveQuote, api.getLiveTrades, marketLifecycle.fail, marketLifecycle.finish, marketLifecycle.markStale, marketLifecycle.start, marketLifecycle.succeed]);

  const fetchSnapshotData = useCallback(async (symbols: readonly string[], options: { attempt?: number } = {}) => {
    const normalizedSymbols = normalizeLiveQuoteSymbols(symbols.join(","));
    const snapshotKey = normalizedSymbols.join(",");
    if (normalizedSymbols.length === 0) {
      return;
    }

    lastSnapshotSymbolsRef.current = normalizedSymbols;
    const token = snapshotLifecycle.start({
      runningMessage: `Refreshing live quote matrix for ${snapshotKey}.`,
      attempt: options.attempt
    });
    if (!token) {
      return;
    }

    token.safeSetState(setRefreshingSnapshot, true);

    try {
      const result = await Promise.allSettled([
        api.getLiveQuotesSnapshot(normalizedSymbols, { signal: token.signal })
      ]);

      if (!token.isCurrent()) {
        snapshotLifecycle.markStale(token.version);
        return;
      }

      token.safeSetState(setSnapshot, (current) => mergeQuoteSnapshot(result[0], current));
      if (result[0].status === "fulfilled") {
        snapshotLifecycle.succeed(token);
      } else {
        snapshotLifecycle.fail(token, result[0].reason, { fallback: "Live quote matrix refresh failed." });
      }
    } finally {
      if (token.isCurrent()) {
        token.safeSetState(setRefreshingSnapshot, false);
      }
      snapshotLifecycle.finish(token);
    }
  }, [api.getLiveQuotesSnapshot, snapshotLifecycle.fail, snapshotLifecycle.finish, snapshotLifecycle.markStale, snapshotLifecycle.start, snapshotLifecycle.succeed]);

  useEffect(() => {
    fetchMarketDataRef.current = fetchMarketData;
  }, [fetchMarketData]);

  useEffect(() => {
    fetchSnapshotDataRef.current = fetchSnapshotData;
  }, [fetchSnapshotData]);

  useEffect(() => {
    pausedRef.current = paused;
  }, [paused]);

  useEffect(() => {
    activeSymbolRef.current = activeSymbol;
  }, [activeSymbol]);

  useEffect(() => {
    symbolSetRef.current = symbolSet;
  }, [symbolSet]);

  // Freezing the tape cancels in-flight refreshes and any armed retry timer so
  // nothing mutates the panels the operator just froze.
  useEffect(() => {
    if (!paused) {
      return;
    }
    marketLifecycle.invalidate();
    snapshotLifecycle.invalidate();
  }, [marketLifecycle.invalidate, paused, snapshotLifecycle.invalidate]);

  // When nothing is subscribed any pending retry would refetch a symbol the
  // operator just removed — drop it. Non-empty transitions are superseded by
  // the polling effects' fresh start() calls instead.
  useEffect(() => {
    if (!activeSymbol) {
      marketLifecycle.invalidate();
    }
  }, [activeSymbol, marketLifecycle.invalidate]);

  useEffect(() => {
    if (symbolSet.length === 0) {
      snapshotLifecycle.invalidate();
    }
  }, [snapshotLifecycle.invalidate, symbolSet]);

  const invalidateMarketRequests = marketLifecycle.invalidate;
  useEffect(() => {
    if (!activeSymbol || paused) {
      return;
    }

    if (marketStreaming) {
      // The stream carries these panels. A request still in flight was read before the frame that
      // is now on screen, so drop it along with any retry.
      invalidateMarketRequests({ resetStatus: true });
      setRefreshing(false);
      return;
    }

    void fetchMarketData(activeSymbol);
    const interval = window.setInterval(() => void fetchMarketData(activeSymbol), LIVE_QUOTES_POLL_INTERVAL_MS);
    return () => window.clearInterval(interval);
  }, [activeSymbol, fetchMarketData, invalidateMarketRequests, marketStreaming, paused]);

  // One frame holds the quote, trades, and order book of the selected symbol, so they are replaced
  // together. They stay in state to survive a pause or a lost stream, and comparing with what is
  // held refills panels that a repeated lookup of the same symbol just cleared.
  useEffect(() => {
    if (!streamedDetail || paused) {
      return;
    }
    if (quote.data === streamedDetail.quote && trades.data === streamedDetail.trades && orderbook.data === streamedDetail.orderBook) {
      return;
    }

    setQuote({ data: streamedDetail.quote, error: null });
    setTrades({ data: streamedDetail.trades, error: null });
    setOrderbook({ data: streamedDetail.orderBook, error: null });
  }, [orderbook.data, paused, quote.data, streamedDetail, trades.data]);

  // Quote ages and the "Stale" state move with the clock. Polling re-reads them; a streamed quiet
  // market sends nothing, so re-read them on the same interval.
  const [ageCheck, setAgeCheck] = useState(0);
  useVisibleInterval(() => setAgeCheck((count) => count + 1), marketStreaming ? LIVE_QUOTES_POLL_INTERVAL_MS : null);

  useEffect(() => {
    if (!quotesStream.snapshot) {
      return;
    }

    const pushed = quotesStream.snapshot;
    setSnapshot((current) => mergeQuoteSnapshot({ status: "fulfilled", value: pushed }, current));
  }, [quotesStream.snapshot]);

  useEffect(() => {
    if (symbolSet.length === 0 || paused) {
      return;
    }

    void fetchSnapshotData(symbolSet);
    if (quotesStream.framesCurrent) {
      // The SSE stream feeds the matrix; polling stays suspended until its frames stop.
      return;
    }

    const interval = window.setInterval(() => void fetchSnapshotData(symbolSet), LIVE_QUOTES_POLL_INTERVAL_MS);
    return () => window.clearInterval(interval);
  }, [fetchSnapshotData, paused, quotesStream.framesCurrent, symbolSet]);

  useEffect(() => {
    const nextSymbolSet = initialLiveMarketDataSymbolSet(route.routeSymbols, route.routeSymbol);
    const nextSymbol = normalizeLiveQuoteSymbol(route.routeSymbol) || (nextSymbolSet[0] ?? "");
    const currentSymbolSetKey = symbolSet.join(",");
    const nextSymbolSetKey = nextSymbolSet.join(",");
    if (nextSymbol === (activeSymbol ?? "") && nextSymbolSetKey === currentSymbolSetKey) {
      return;
    }

    setSymbolInputState(nextSymbolSet.join(", "));
    setSymbolSet(nextSymbolSet);
    setSubmittedEmptySymbol(false);
    setActiveSymbol(nextSymbol || null);
    resetMarketState();
    resetSelectedPanels();
  }, [activeSymbol, resetMarketState, resetSelectedPanels, route.routeSymbol, route.routeSymbols, symbolSet]);

  const setSymbolInput = useCallback((value: string) => {
    setSymbolInputState(value);
    setSubmittedEmptySymbol(false);
  }, []);

  const lookup = useMemo(() => buildLiveQuoteSymbolLookupViewModel({
    inputValue: symbolInput,
    activeSymbol,
    submittedEmpty: submittedEmptySymbol
  }), [activeSymbol, submittedEmptySymbol, symbolInput]);

  const snapshotQuote = snapshot.data?.quotes.find((row) => row.symbol === activeSymbol);
  const tradeHistoryAt = tradeCaptureTime(activeSymbol, trades);
  const emptyTapeAt = trades.data?.trades.length === 0 ? tradeHistoryAt : undefined;
  const currentFrame = quotesStream.framesCurrent && quotesStream.snapshot?.timestamp === snapshot.data?.timestamp;
  const quotePanel = useReuseUnchanged(useMemo(() => buildLiveQuotesQuoteSection({
    activeSymbol,
    quote,
    snapshotQuote,
    snapshotAt: snapshot.data?.timestamp,
    emptyTapeAt,
    currentFrame,
    refreshing
  }), [activeSymbol, currentFrame, emptyTapeAt, quote, refreshing, snapshot.data?.timestamp, snapshotQuote]));
  const depthPanel = useMemo(() => buildLiveQuotesDepthSection({
    activeSymbol,
    book: orderbook.data,
    error: orderbook.error,
    refreshing,
    selectedDepthLevelId,
    selectDepthLevel: setSelectedDepthLevelId
  }), [activeSymbol, orderbook.data, orderbook.error, refreshing, selectedDepthLevelId]);
  const tradeHistory = trades.data?.trades ?? null;
  const tradesPanel = useMemo(() => buildLiveQuotesTradesSection({
    activeSymbol,
    tradeHistory,
    error: trades.error,
    refreshing,
    selectedTradeId,
    selectTrade: setSelectedTradeId,
    tradeTableLimit: LIVE_QUOTES_TRADE_TABLE_LIMIT
  }), [activeSymbol, refreshing, selectedTradeId, tradeHistory, trades.error]);
  const market = useMemo(
    () => composeLiveQuotesMarketViewModel(activeSymbol, quotePanel, depthPanel, tradesPanel, tradeHistoryAt),
    [activeSymbol, depthPanel, quotePanel, tradesPanel, tradeHistoryAt]
  );
  const panels = useMemo(
    () => ({ quote: quotePanel, depth: depthPanel, trades: tradesPanel }),
    [depthPanel, quotePanel, tradesPanel]
  );

  const selectSymbol = useCallback((symbol: string) => {
    const next = normalizeLiveQuoteSymbol(symbol);
    if (!next || next === activeSymbol) {
      return;
    }

    setActiveSymbol(next);
    resetMarketState();
    resetSelectedPanels();
    if (route.setRouteSymbols) {
      route.setRouteSymbols(symbolSet, next);
    } else {
      route.setRouteSymbol(next);
    }
  }, [activeSymbol, resetMarketState, resetSelectedPanels, route, symbolSet]);

  const removeSelectedSymbol = useCallback(() => {
    if (!activeSymbol) {
      return;
    }

    const nextSet = symbolSet.filter((symbol) => symbol !== activeSymbol);
    const nextActiveSymbol = nextSet[0] ?? null;
    setSymbolSet(nextSet);
    setActiveSymbol(nextActiveSymbol);
    setSymbolInputState(nextSet.join(", "));
    resetMarketState();
    resetSelectedPanels();
    setSnapshot((current) => current.data ? {
      ...current,
      data: {
        ...current.data,
        count: current.data.quotes.filter((row) => row.symbol !== activeSymbol).length,
        quotes: current.data.quotes.filter((row) => row.symbol !== activeSymbol)
      }
    } : current);
    if (route.setRouteSymbols) {
      route.setRouteSymbols(nextSet, nextActiveSymbol);
    } else {
      route.setRouteSymbol(nextActiveSymbol ?? "");
    }
  }, [activeSymbol, resetMarketState, resetSelectedPanels, route, symbolSet]);

  const applySymbolSet = useCallback((symbols: readonly string[]) => {
    const nextSet = [...symbols];
    const nextActiveSymbol = nextSet[0] ?? null;
    setSymbolSet(nextSet);
    setActiveSymbol(nextActiveSymbol);
    setSymbolInputState(nextSet.join(", "));
    setSubmittedEmptySymbol(false);
    resetMarketState();
    resetSelectedPanels();
    if (route.setRouteSymbols) {
      route.setRouteSymbols(nextSet, nextActiveSymbol);
    } else {
      route.setRouteSymbol(nextActiveSymbol ?? "");
    }
  }, [resetMarketState, resetSelectedPanels, route]);
  const loadStarterSet = useCallback(() => applySymbolSet(LIVE_QUOTES_DEFAULT_SYMBOL_SET), [applySymbolSet]);

  // Start from the watchlist when the route and the pinned set name nothing. Read once per
  // screen; an operator who adds symbols first (or a failed read) leaves the list as it is.
  const watchlistRequested = useRef(false);
  const getWatchlistSymbols = api.getWatchlistSymbols;
  const listIsEmpty = symbolSet.length === 0 && !activeSymbol;
  useEffect(() => {
    if (!getWatchlistSymbols || !listIsEmpty || watchlistRequested.current) return undefined;
    watchlistRequested.current = true;
    const controller = new AbortController();
    let settled = false;
    void getWatchlistSymbols({ signal: controller.signal })
      .then((records) => {
        settled = true;
        if (controller.signal.aborted) return;
        const symbols = normalizeLiveQuoteSymbols(records.filter((record) => record.status !== "Archived").map((record) => record.symbol).join(","));
        if (symbols.length > 0) applySymbolSet(symbols);
      })
      .catch(() => { settled = true; });
    return () => {
      if (!settled) {
        controller.abort();
        watchlistRequested.current = false;
      }
    };
  }, [getWatchlistSymbols, listIsEmpty, applySymbolSet]);

  const pinSymbolSet = useCallback(() => {
    persistLiveMarketDataPinnedSet(symbolSet);
  }, [symbolSet]);

  const togglePaused = useCallback(() => {
    setPaused((current) => !current);
  }, []);

  const workspace = useReuseUnchanged(useMemo(() => {
    // The builder reads the clock for quote ages; each check means it is time to read it again.
    void ageCheck;
    return buildLiveMarketDataWorkspaceViewModel({
      symbolSet,
      selectedSymbol: activeSymbol,
      snapshot,
      snapshotRefreshing: refreshingSnapshot,
      market,
      paused,
      streaming: marketStreaming,
      selectSymbol,
      removeSelectedSymbol,
      loadStarterSet,
      pinSymbolSet,
      togglePaused
    });
  }, [
    activeSymbol,
    ageCheck,
    loadStarterSet,
    market,
    marketStreaming,
    paused,
    pinSymbolSet,
    refreshingSnapshot,
    removeSelectedSymbol,
    selectSymbol,
    snapshot,
    symbolSet,
    togglePaused
  ]));

  const submitLookup = useCallback((event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const nextSet = normalizeLiveQuoteSymbols(symbolInput);
    const next = nextSet[0] ?? "";
    if (nextSet.length === 0) {
      setSubmittedEmptySymbol(true);
      return;
    }

    setSubmittedEmptySymbol(false);
    setSymbolSet(nextSet);
    resetMarketState();
    setActiveSymbol(next);
    resetSelectedPanels();
    if (route.setRouteSymbols) {
      route.setRouteSymbols(nextSet, next);
    } else {
      route.setRouteSymbol(next);
    }
  }, [resetMarketState, resetSelectedPanels, route, symbolInput]);

  const refreshMarketData = useCallback(async () => {
    await Promise.all([
      // Streamed panels are already current, and a separate read of each part could split them.
      activeSymbol && !marketStreaming ? fetchMarketData(activeSymbol) : Promise.resolve(),
      symbolSet.length > 0 ? fetchSnapshotData(symbolSet) : Promise.resolve()
    ]);
  }, [activeSymbol, fetchMarketData, fetchSnapshotData, marketStreaming, symbolSet]);
  const refreshCommand = useReuseUnchanged(buildLiveQuoteRefreshCommand(activeSymbol, refreshing || refreshingSnapshot));
  const polledAt = marketLifecycle.status.lastSucceededAt;

  return {
    symbolInput,
    setSymbolInput,
    activeSymbol,
    lookup,
    workspace,
    market,
    panels,
    quickTrade,
    refreshCommand,
    updateCadenceLabel: marketStreaming
      ? "Updates as prices change unless paused."
      : `Refreshes every ${LIVE_QUOTES_POLL_INTERVAL_MS / 1000}s unless paused.`,
    submitLookup,
    refreshMarketData,
    requestStatus: {
      market: marketLifecycle.status,
      snapshot: snapshotLifecycle.status,
      orderSubmission: quickTrade.requestStatus
    },
    quoteStreamHealthy: quotesStream.framesCurrent,
    marketStreaming,
    marketUpdatedAt: marketStreamedAt && (!polledAt || marketStreamedAt > polledAt) ? marketStreamedAt : polledAt
  };
}

export function normalizeLiveQuoteSymbol(value: string): string {
  return value.trim().toUpperCase();
}

export function normalizeLiveQuoteSymbols(value: string): string[] {
  const seen = new Set<string>();
  const symbols: string[] = [];
  for (const candidate of value.split(/[\s,;|]+/)) {
    const normalized = normalizeLiveQuoteSymbol(candidate);
    // Removing a pair separator would silently request a different instrument.
    const symbol = normalized.includes("/")
      ? (isMarketPair(normalized) ? normalized : "")
      : normalized.replace(/[^A-Z0-9.-]/g, "");
    if (!symbol || seen.has(symbol)) {
      continue;
    }

    seen.add(symbol);
    symbols.push(symbol);
    if (symbols.length >= LIVE_QUOTES_MAX_SYMBOL_SET_SIZE) {
      break;
    }
  }

  return symbols;
}

export function initialLiveMarketDataSymbolSet(routeSymbols: string | undefined, routeSymbol: string): string[] {
  const requested = normalizeLiveQuoteSymbols(routeSymbols || routeSymbol);
  if (requested.length > 0) {
    return requested;
  }

  return readLiveMarketDataPinnedSet();
}

export function readLiveMarketDataPinnedSet(): string[] {
  if (typeof window === "undefined") {
    return [];
  }

  try {
    const raw = window.localStorage.getItem(LIVE_QUOTES_PINNED_SET_STORAGE_KEY);
    if (!raw) {
      return [];
    }

    const parsed: unknown = JSON.parse(raw);
    return Array.isArray(parsed) ? normalizeLiveQuoteSymbols(parsed.join(",")) : [];
  } catch {
    return [];
  }
}

export function persistLiveMarketDataPinnedSet(symbols: readonly string[]) {
  if (typeof window === "undefined") {
    return;
  }

  const normalized = normalizeLiveQuoteSymbols(symbols.join(","));
  if (normalized.length === 0) {
    window.localStorage.removeItem(LIVE_QUOTES_PINNED_SET_STORAGE_KEY);
    return;
  }

  window.localStorage.setItem(LIVE_QUOTES_PINNED_SET_STORAGE_KEY, JSON.stringify(normalized));
}

export function buildLiveQuoteSymbolLookupViewModel({
  inputValue,
  activeSymbol,
  submittedEmpty
}: {
  inputValue: string;
  activeSymbol: string | null;
  submittedEmpty: boolean;
}): LiveQuoteSymbolLookupViewModel {
  const normalizedSymbols = normalizeLiveQuoteSymbols(inputValue);
  const normalizedSymbol = normalizedSymbols.join(", ");
  const inputInvalid = submittedEmpty && normalizedSymbols.length === 0;
  const disabledReason = normalizedSymbols.length === 0
    ? "Enter a symbol before loading live market data."
    : null;
  const symbolLabel = normalizedSymbols.length > 1
    ? `${normalizedSymbols.length} symbols`
    : normalizedSymbols[0] ?? "";

  return {
    inputId: "live-quote-symbol",
    statusId: "live-quote-symbol-status",
    formLabel: "Live market data symbol set",
    inputLabel: "Symbol",
    inputPlaceholder: "Enter symbols (e.g. AAPL, MSFT, SPY)",
    normalizedSymbol,
    inputInvalid,
    command: {
      label: "Add symbol set",
      ariaLabel: normalizedSymbols.length > 1
        ? `Load live market data for ${symbolLabel}`
        : symbolLabel
          ? `View live quote for ${symbolLabel}`
          : "View live quote",
      disabled: disabledReason !== null,
      disabledReason
    },
    status: buildLiveQuoteSymbolLookupStatus({
      activeSymbol,
      normalizedSymbol,
      inputInvalid
    })
  };
}

export function mergeLiveQuotesLoadState<T>(
  result: PromiseSettledResult<T>,
  current: LiveQuotesLoadState<T>,
  fallbackMessage: string
): LiveQuotesLoadState<T> {
  if (result.status === "fulfilled") {
    return { data: result.value, error: null };
  }

  const message = result.reason instanceof Error && result.reason.message
    ? result.reason.message
    : fallbackMessage;
  return { data: current.data, error: message };
}

export function buildLiveQuoteRefreshCommand(
  activeSymbol: string | null,
  refreshing: boolean
): LiveQuoteRefreshCommandViewModel | null {
  if (!activeSymbol) {
    return null;
  }

  return {
    // Asks the market-data provider for new quotes on demand, so it is named for that work.
    label: refreshing ? "Fetching" : "Fetch latest",
    ariaLabel: refreshing ? `Fetching latest live data for ${activeSymbol}` : `Fetch latest live data for ${activeSymbol}`,
    disabled: refreshing,
    disabledReason: refreshing ? "Live market data is already being fetched." : null,
    busy: refreshing
  };
}

function mergeQuoteSnapshot(
  result: PromiseSettledResult<QuotesSnapshotResponse>,
  current: LiveQuotesLoadState<QuotesSnapshotResponse>
): LiveQuotesLoadState<QuotesSnapshotResponse> {
  const next = mergeLiveQuotesLoadState(result, current, "Failed to load quote matrix");
  if (!next.data || next.error || !current.data) return next;
  if (isOlderSnapshot(next.data.timestamp, current.data.timestamp)) return current;
  const previous = new Map(current.data.quotes.map((row) => [row.symbol, row]));
  const quotes = next.data.quotes.map((row) => retainLatestQuote(row, previous.get(row.symbol)));
  return { ...next, data: { ...next.data, quotes } };
}

export function buildLiveMarketDataWorkspaceViewModel({
  symbolSet,
  selectedSymbol,
  snapshot,
  snapshotRefreshing,
  market,
  paused,
  streaming = false,
  selectSymbol,
  removeSelectedSymbol,
  loadStarterSet,
  pinSymbolSet,
  togglePaused
}: {
  symbolSet: readonly string[];
  selectedSymbol: string | null;
  snapshot: LiveQuotesLoadState<QuotesSnapshotResponse>;
  snapshotRefreshing: boolean;
  market: LiveQuotesMarketDataViewModel;
  paused: boolean;
  streaming?: boolean;
  selectSymbol: (symbol: string) => void;
  removeSelectedSymbol: () => void;
  loadStarterSet: () => void;
  pinSymbolSet: () => void;
  togglePaused: () => void;
}): LiveMarketDataWorkspaceViewModel {
  const quoteBySymbol = new Map((snapshot.data?.quotes ?? []).map((quote) => [quote.symbol, quote]));
  if (selectedSymbol) {
    const polled = quoteSnapshotFromSelectedMarket(selectedSymbol, market);
    const snapshotQuote = quoteBySymbol.get(selectedSymbol);
    if (market.preferPolledQuote && selectedSymbol === market.activeSymbol) {
      if (polled) quoteBySymbol.set(selectedSymbol, retainLatestQuote(polled, snapshotQuote));
      else quoteBySymbol.delete(selectedSymbol);
    } else if (polled) {
      quoteBySymbol.set(selectedSymbol, snapshotQuote ? retainLatestQuote(snapshotQuote, polled) : polled);
    }
    // The BBO and trades have independent capture clocks. Refreshing the BBO
    // after a failed tape poll must not resurrect a sale the snapshot retired.
    const book = quoteBySymbol.get(selectedSymbol);
    if (selectedSymbol === market.activeSymbol && book && snapshotQuote && sameQuoteFeed(book, snapshotQuote)) {
      const newerTape = market.tradeHistoryAt && isOlderSnapshot(snapshot.data?.timestamp, market.tradeHistoryAt);
      const last = newerTape ? matchingTrade(market.tradeHistory[0], book) : null;
      quoteBySymbol.set(selectedSymbol, {
        ...book,
        lastPrice: newerTape ? last?.price ?? null : snapshotQuote.lastPrice,
        lastSize: newerTape ? last?.exactSize ?? last?.size ?? null : snapshotQuote.lastSize,
        lastTradeTimestamp: newerTape ? last?.timestamp ?? null : snapshotQuote.lastTradeTimestamp,
        session: newerTape && !last && !market.quoteRow?.session ? null : book.session
      });
    }
  }
  const matrixRows = symbolSet.map((symbol) => buildLiveQuoteMatrixRow({
    symbol,
    quote: quoteBySymbol.get(symbol) ?? null,
    selected: symbol === selectedSymbol
  }));
  const selectedRow = matrixRows.find((row) => row.selected) ?? matrixRows[0] ?? null;
  const selectedQuote = selectedRow ? quoteBySymbol.get(selectedRow.symbol) ?? null : null;
  const hasAnyLoadedQuote = matrixRows.some((row) => row.stateTone !== "default");
  const snapshotState = buildPanelState({
    loading: snapshotRefreshing && !snapshot.data && !snapshot.error,
    error: snapshot.error,
    ready: matrixRows.length > 0 && hasAnyLoadedQuote,
    emptyMessage: symbolSet.length === 0
      ? "No symbols selected. Load the starter set or enter symbols to begin monitoring."
      : "Waiting for the quote matrix to return current rows.",
    loadingMessage: `Loading quote matrix for ${formatCount(symbolSet.length, "symbol")}…`
  });
  const diagnostics = buildLiveMarketDataDiagnostics({
    snapshot,
    snapshotRefreshing,
    matrixRows,
    market,
    paused
  });
  const selectedDetail = buildLiveMarketDataDetail(selectedRow, selectedQuote, market);

  return {
    title: "Live quotes",
    description: "Monitor trades, bid and ask prices, spreads and quote age for the selected symbols.",
    symbolSet: [...symbolSet],
    symbolSetLabel: symbolSet.join(", "),
    hasSymbols: symbolSet.length > 0,
    selectedSymbol: selectedRow?.symbol ?? null,
    selectedSymbolSummary: selectedRow
      ? `${selectedRow.symbol} ${selectedRow.stateLabel}; bid ${selectedRow.bidLabel}, ask ${selectedRow.askLabel}, spread ${selectedRow.spreadLabel}.`
      : "",
    matrixRows,
    selectedDetail,
    diagnostics,
    marketStatusBadges: buildLiveMarketStatusBadges(matrixRows, diagnostics, paused, streaming),
    commands: buildLiveMarketDataCommands({
      selectedSymbol: selectedRow?.symbol ?? null,
      symbolSet,
      paused,
      snapshotRefreshing
    }),
    matrixTableLabel: "Live quote matrix",
    matrixEmptyText: "No symbols are in the quote matrix.",
    snapshotState,
    paused,
    selectSymbol,
    removeSelectedSymbol,
    loadStarterSet,
    pinSymbolSet,
    togglePaused
  };
}

function buildLiveQuoteMatrixRow({
  symbol,
  quote,
  selected
}: {
  symbol: string;
  quote: QuotesSnapshotItem | null;
  selected: boolean;
}): LiveQuoteMatrixRowViewModel {
  const quoteAgeMs = quote ? Date.now() - new Date(quote.timestamp).getTime() : null;
  const ageUnknown = quoteAgeMs !== null && (!Number.isFinite(quoteAgeMs) || quoteAgeMs < 0);
  const delayed = isDelayedQuote(quote);
  const stale = quoteAgeMs !== null && quoteAgeMs > LIVE_QUOTES_POLL_INTERVAL_MS * 3;
  const hasBid = !!quote && quote.bidPrice > 0;
  const hasAsk = !!quote && quote.askPrice > 0;
  const incomplete = !hasBid || !hasAsk;
  const stateTone: LiveQuoteMatrixRowViewModel["stateTone"] = !quote
    ? "default"
    : ageUnknown || delayed || stale || incomplete
      ? "warning"
      : quote.spread !== null && quote.midPrice !== null && quote.midPrice > 0 && quote.spread / quote.midPrice > 0.005
        ? "warning"
        : "success";
  const availability = hasBid ? "Bid only" : hasAsk ? "Ask only" : "Empty market";
  const freshness = ageUnknown ? "Age unknown" : delayed ? "Delayed" : stale ? "Stale" : null;
  const stateLabel = !quote ? "Waiting" : incomplete ? availability : freshness ?? (stateTone === "warning" ? "Wide spread" : "Live");
  const spreadLabel = incomplete ? LIVE_QUOTES_EMPTY_VALUE : formatMarketPrice(quote?.spread, symbol);
  const venueLabel = (quote && quoteVenue(quote)) ?? "Unreported";
  const bidLabel = quote ? formatPriceSize(quote.bidPrice, quoteSideSize(quote, "bid"), quote.origin?.sizesUnavailable, symbol) : LIVE_QUOTES_EMPTY_VALUE;
  const askLabel = quote ? formatPriceSize(quote.askPrice, quoteSideSize(quote, "ask"), quote.origin?.sizesUnavailable, symbol) : LIVE_QUOTES_EMPTY_VALUE;
  const lastTradeAgeLabel = quote?.lastTradeTimestamp ? formatRelativeAge(quote.lastTradeTimestamp) : LIVE_QUOTES_EMPTY_VALUE;

  return {
    id: symbol,
    symbol,
    bidLabel,
    askLabel,
    lastLabel: formatMarketPrice(quote?.lastPrice, symbol),
    spreadLabel,
    venueLabel,
    sequenceLabel: quote ? formatMarketSize(quote.sequenceNumber) : LIVE_QUOTES_EMPTY_VALUE,
    providerLabel: quoteFeedLabel(quote, quote?.streamId ?? "No stream"),
    quoteAgeLabel: ageUnknown ? "Age unknown" : quote ? formatRelativeAge(quote.timestamp) : "No quote",
    tickRateLabel: lastTradeAgeLabel === LIVE_QUOTES_EMPTY_VALUE ? "No tape" : `Last print ${lastTradeAgeLabel}`,
    stateLabel,
    stateTone,
    selected,
    ariaLabel: `${symbol}. ${stateLabel}. Bid ${hasBid ? bidLabel : "not available"}. Ask ${hasAsk ? askLabel : "not available"}. Spread ${spreadLabel}. Venue ${venueLabel}. Quote age ${quote ? formatRelativeAge(quote.timestamp) : "not available"}.`,
    selectAriaLabel: `Inspect ${symbol} live market data`
  };
}

// A Polygon trade's stream ID may be its print ID rather than its feed.
function matchingTrade(candidate: TradeDataResponse | undefined, quote: NonNullable<QuotesResponse["quote"]>) {
  return candidate?.symbol === quote.symbol && candidate.origin?.feed === quote.origin?.feed ? candidate : null;
}

function quoteSnapshotFromSelectedMarket(
  symbol: string,
  market: LiveQuotesMarketDataViewModel
): QuotesSnapshotItem | null {
  const quote = market.quoteRow;
  if (!quote || symbol !== quote.symbol) {
    return null;
  }

  if ("lastTradeTimestamp" in quote) return quote as QuotesSnapshotItem;
  const latestTrade = matchingTrade(market.tradeHistory[0], quote);
  return {
    symbol,
    timestamp: quote.timestamp,
    bidPrice: quote.bidPrice,
    bidSize: quote.bidSize,
    askPrice: quote.askPrice,
    askSize: quote.askSize,
    midPrice: quote.midPrice,
    spread: quote.spread,
    origin: quote.origin,
    lastPrice: latestTrade?.price ?? quote.session?.last ?? null,
    lastSize: latestTrade?.exactSize ?? latestTrade?.size ?? null,
    lastTradeTimestamp: latestTrade?.timestamp ?? quote.session?.lastTradeAt ?? null,
    sequenceNumber: quote.sequenceNumber,
    isProviderSequence: quote.isProviderSequence,
    streamId: quote.streamId,
    venue: quote.venue,
    session: quote.session
  };
}

function buildLiveMarketDataDetail(
  selectedRow: LiveQuoteMatrixRowViewModel | null,
  selectedQuote: QuotesSnapshotItem | null,
  market: LiveQuotesMarketDataViewModel
): LiveMarketDataDetailViewModel {
  if (!selectedRow) {
    return {
      ariaLabel: "Selected symbol summary",
      title: "No symbol selected",
      subtitle: "Load a symbol set to inspect detail",
      description: "Select a row to inspect the quote status, venue, spread and quote age.",
      statusLabel: "Empty",
      statusTone: "default",
      fields: []
    };
  }

  const midLabel = formatMarketPrice(selectedQuote && selectedQuote.bidPrice > 0 && selectedQuote.askPrice > 0 ? selectedQuote.midPrice : null, selectedRow.symbol);
  const session = selectedQuote ? selectedQuote.session : market.quoteRow?.session ?? null;
  return {
    ariaLabel: `${selectedRow.symbol} selected symbol summary`,
    title: `${selectedRow.symbol} live summary`,
    subtitle: `${selectedRow.venueLabel} · ${selectedRow.providerLabel}`,
    description: `BBO ${selectedRow.bidLabel} / ${selectedRow.askLabel}. Status ${selectedRow.stateLabel}; spread state is shown with text and tone.`,
    statusLabel: selectedRow.stateLabel,
    statusTone: selectedRow.stateTone,
    fields: [
      { id: "bid", label: "Bid x size", value: selectedRow.bidLabel },
      { id: "ask", label: "Ask x size", value: selectedRow.askLabel },
      { id: "last", label: "Last print", value: selectedRow.lastLabel },
      { id: "mid", label: "Mid", value: midLabel },
      { id: "spread", label: "Spread", value: selectedRow.spreadLabel },
      { id: "quote-age", label: "Quote age", value: selectedRow.quoteAgeLabel },
      { id: "tick-health", label: "Tick health", value: selectedRow.tickRateLabel },
      { id: "session", label: "Session", value: session ? `${session.sessionDate} ${formatChange(session.change, selectedRow.symbol)} (${formatChangePct(session.changePercent)})` : LIVE_QUOTES_EMPTY_VALUE }
    ]
  };
}

function buildLiveMarketDataDiagnostics({
  snapshot,
  snapshotRefreshing,
  matrixRows,
  market,
  paused
}: {
  snapshot: LiveQuotesLoadState<QuotesSnapshotResponse>;
  snapshotRefreshing: boolean;
  matrixRows: readonly LiveQuoteMatrixRowViewModel[];
  market: LiveQuotesMarketDataViewModel;
  paused: boolean;
}): LiveMarketDataDiagnosticsViewModel {
  const warningRows = matrixRows.filter((row) => row.stateTone === "warning").length;
  const waitingRows = matrixRows.filter((row) => row.stateTone === "default").length;
  const errorCount = [snapshot.error, market.quoteState.status === "error" ? market.quoteState.message : null, market.orderbookState.status === "error" ? market.orderbookState.message : null, market.tradesState.status === "error" ? market.tradesState.message : null].filter(Boolean).length;
  const statusTone: LiveMarketDataDiagnosticsViewModel["statusTone"] = errorCount > 0
    ? "danger"
    : paused || warningRows > 0 || waitingRows > 0
      ? "warning"
      : "success";
  const statusLabel = errorCount > 0 ? "Degraded" : paused ? "Paused" : statusTone === "warning" ? "Review" : "Healthy";
  const throughputLabel = market.tradeHistory.length > 0
    ? `${formatCount(market.tradeHistory.length, "print")} buffered`
    : "No tape prints buffered";
  const providerLatencyLabel = matrixRows.length > 0
    ? `${formatCount(matrixRows.filter((row) => row.stateTone === "success").length, "symbol")} live`
    : "No provider ticks";
  const connectionQualityLabel = errorCount > 0
    ? `${formatCount(errorCount, "data request")} failed`
    : snapshotRefreshing
      ? "Refreshing"
      : paused
        ? "Updates paused"
        : matrixRows.length === 0 ? "Connected" : snapshot.data ? "Meridian responding" : "Awaiting snapshot";
  const tickHealthLabel = warningRows > 0
    ? `${formatCount(warningRows, "symbol")} ${warningRows === 1 ? "needs" : "need"} review`
    : waitingRows > 0
      ? `${formatCount(waitingRows, "symbol")} waiting`
      : "Ticks current";

  return {
    statusLabel,
    statusTone,
    summary: "Quote age starts at the source timestamp. A refresh can return an earlier quote or a delayed feed.",
    providerLatencyLabel,
    throughputLabel,
    connectionQualityLabel,
    tickHealthLabel,
    items: [
      { id: "provider-latency", label: "Current quotes", value: providerLatencyLabel },
      { id: "throughput", label: "Recent trades", value: throughputLabel },
      { id: "connection", label: "Dashboard requests", value: connectionQualityLabel },
      { id: "tick-health", label: "Quote status", value: tickHealthLabel }
    ]
  };
}

function buildLiveMarketStatusBadges(
  rows: readonly LiveQuoteMatrixRowViewModel[],
  diagnostics: LiveMarketDataDiagnosticsViewModel,
  paused: boolean,
  streaming: boolean
): LiveMarketDataMarketStatusBadgeViewModel[] {
  return [
    {
      id: "connection",
      label: "Connection",
      // With no symbols there is no feed to judge, so "Connected" would read as an all-clear.
      value: rows.length === 0 && diagnostics.connectionQualityLabel === "Connected" ? "Connected · no symbols subscribed" : diagnostics.connectionQualityLabel,
      tone: rows.length === 0 ? "default" : diagnostics.statusTone,
      ariaLabel: `Connection ${rows.length === 0 && diagnostics.connectionQualityLabel === "Connected" ? "connected, no symbols subscribed" : diagnostics.connectionQualityLabel}`
    },
    ...(rows.length === 0 ? [] : [{
      id: "coverage",
      label: "Coverage",
      value: `${rows.filter((row) => row.stateTone === "success").length}/${rows.length || 0} live`,
      tone: rows.length === 0 ? "default" : rows.every((row) => row.stateTone === "success") ? "success" : "warning",
      ariaLabel: `${rows.filter((row) => row.stateTone === "success").length} of ${rows.length || 0} symbols live`
    } satisfies LiveMarketDataMarketStatusBadgeViewModel]),
    {
      id: "updates",
      label: "Updates",
      value: paused ? "Paused" : streaming ? "Live" : `${LIVE_QUOTES_POLL_INTERVAL_MS / 1000}s`,
      tone: paused ? "warning" : "success",
      ariaLabel: paused ? "Updates paused" : streaming ? "Updates as prices change" : `Updates every ${LIVE_QUOTES_POLL_INTERVAL_MS / 1000} seconds`
    }
  ];
}

function buildLiveMarketDataCommands({
  selectedSymbol,
  symbolSet,
  paused,
  snapshotRefreshing
}: {
  selectedSymbol: string | null;
  symbolSet: readonly string[];
  paused: boolean;
  snapshotRefreshing: boolean;
}): Record<LiveMarketDataCommandId, LiveMarketDataCommandViewModel> {
  const noSelectionReason = selectedSymbol ? null : "Select a symbol before using this action.";
  return {
    "add-symbol": {
      id: "add-symbol",
      label: "Add symbol",
      ariaLabel: "Add symbols to the live market data workspace",
      href: null,
      disabled: false,
      disabledReason: null
    },
    "remove-symbol": {
      id: "remove-symbol",
      label: "Remove symbol",
      ariaLabel: selectedSymbol ? `Remove ${selectedSymbol} from the live market data workspace` : "Remove selected symbol",
      href: null,
      disabled: selectedSymbol === null,
      disabledReason: noSelectionReason
    },
    "pin-set": {
      id: "pin-set",
      label: "Pin set",
      ariaLabel: `Pin current symbol set: ${symbolSet.join(", ") || "empty"}`,
      href: null,
      disabled: symbolSet.length === 0,
      disabledReason: symbolSet.length === 0 ? "Add at least one symbol before pinning the set." : null
    },
    "open-order-book": {
      id: "open-order-book",
      label: "Open order book",
      ariaLabel: selectedSymbol ? `Open order book for ${selectedSymbol}` : "Open order book",
      href: selectedSymbol ? `/data/quotes?symbol=${encodeURIComponent(selectedSymbol)}#order-book` : null,
      disabled: selectedSymbol === null,
      disabledReason: noSelectionReason
    },
    "open-replay": {
      id: "open-replay",
      label: "Open replay",
      ariaLabel: selectedSymbol ? `Open replay workflow for ${selectedSymbol}` : "Open replay workflow",
      href: selectedSymbol ? `/trading/readiness?symbol=${encodeURIComponent(selectedSymbol)}#session-replay` : null,
      disabled: selectedSymbol === null,
      disabledReason: noSelectionReason
    },
    "open-ticket": {
      id: "open-ticket",
      label: "Open ticket",
      ariaLabel: selectedSymbol ? `Open trade ticket for ${selectedSymbol}` : "Open trade ticket",
      href: selectedSymbol ? `/data/quotes?symbol=${encodeURIComponent(selectedSymbol)}#quick-ticket` : null,
      disabled: selectedSymbol === null,
      disabledReason: noSelectionReason
    },
    "pause-updates": {
      id: "pause-updates",
      label: paused ? "Resume updates" : "Pause updates",
      ariaLabel: paused ? "Resume live market data updates" : "Pause live market data updates",
      href: null,
      disabled: snapshotRefreshing,
      disabledReason: snapshotRefreshing ? "Wait for the current refresh to complete before pausing updates." : null,
      pressed: paused
    },
    "reset-layout": {
      id: "reset-layout",
      label: "Reset layout",
      ariaLabel: "Reset live market data workspace to starter symbols",
      href: null,
      disabled: false,
      disabledReason: null
    }
  };
}

function formatRelativeAge(iso: string | null | undefined): string {
  if (!iso) return LIVE_QUOTES_EMPTY_VALUE;
  const then = new Date(iso).getTime();
  if (!Number.isFinite(then)) return LIVE_QUOTES_EMPTY_VALUE;
  const elapsedMs = Math.max(0, Date.now() - then);
  if (elapsedMs < 1000) return "just now";
  const seconds = Math.round(elapsedMs / 1000);
  if (seconds < 60) return `${seconds}s ago`;
  return formatRelativeTime(then, then + elapsedMs);
}

function formatCount(count: number, noun: string): string {
  return pluralizeCount(count, noun, { localizeCount: true });
}

function buildLiveQuoteSymbolLookupStatus({
  activeSymbol,
  normalizedSymbol,
  inputInvalid
}: {
  activeSymbol: string | null;
  normalizedSymbol: string;
  inputInvalid: boolean;
}): LiveQuoteSymbolLookupStatusViewModel {
  if (inputInvalid) {
    return {
      id: "live-quote-symbol-status",
      role: "alert",
      message: "Enter a symbol before loading live market data.",
      toneClass: "text-danger"
    };
  }

  if (normalizedSymbol && normalizedSymbol !== activeSymbol) {
    const count = normalizeLiveQuoteSymbols(normalizedSymbol).length;
    return {
      id: "live-quote-symbol-status",
      role: "status",
      message: count > 1 ? `Ready to load ${count} symbols.` : `Ready to load ${normalizedSymbol}.`,
      toneClass: "text-muted-foreground"
    };
  }

  if (activeSymbol) {
    return {
      id: "live-quote-symbol-status",
      role: "status",
      message: `${activeSymbol} live market panels are active.`,
      toneClass: "text-muted-foreground"
    };
  }

  return {
    id: "live-quote-symbol-status",
    role: "status",
    message: "Enter a symbol to load live BBO, recent trades, and L2 depth.",
    toneClass: "text-muted-foreground"
  };
}
