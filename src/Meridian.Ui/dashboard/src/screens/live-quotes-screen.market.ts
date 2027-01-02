// Market panels for the live quotes screen: the quote, order-book, and trade sections, each built
// from its own input so a change to one does not rebuild the others.
import { formatDecimal, formatFixed, formatNumber, formatTimestamp } from "@/lib/format";
import { sumAmounts } from "@/lib/exact-decimal";
import { isNewerPublication, isOlderSnapshot, sameQuoteFeed } from "@/lib/quote-publication";
import {
  buildBboPanels, buildQuoteMetrics, formatMarketPrice, formatMarketSize,
  LIVE_QUOTES_EMPTY_VALUE, quoteVenue
} from "./live-quotes-screen.bbo";
import {
  isOffExchangeReport, liveQuoteTradeId, liveTradeChartEvidence, tradePrintLabel,
  tradeQuantityUnit, tradeSequence, tradeSourceTime, tradeVenueLabel
} from "./live-quotes-screen.trade-evidence";
import type {
  IntradayMetrics,
  LiveQuotesDepthLevelDetailViewModel,
  LiveQuotesDepthLevelViewModel,
  LiveQuotesLoadState,
  LiveQuotesMarketDataViewModel,
  LiveQuotesPanelState,
  LiveQuotesPriceChartViewModel,
  LiveQuotesSessionStatsViewModel,
  LiveQuotesSparklinePointViewModel,
  LiveQuotesSparklineViewModel,
  LiveQuotesTradeDetailViewModel,
  LiveQuotesTradeRowViewModel
} from "./live-quotes-screen.view-model";
import type {
  OrderBookLevelDto,
  OrderBookResponse,
  QuotesResponse,
  QuotesSnapshotItem,
  SessionStatsDto,
  TradeDataResponse,
  TradesResponse
} from "@/types";

export type LiveQuotesQuoteSection = Pick<
  LiveQuotesMarketDataViewModel,
  "quoteRow" | "preferPolledQuote" | "bboPanels" | "quoteMetrics" | "sessionStats" | "quoteState"
>;

export type LiveQuotesDepthSection = Pick<
  LiveQuotesMarketDataViewModel,
  "orderbook" | "depthLadder" | "stale" | "orderbookState" | "orderbookDescription"
>;

export type LiveQuotesTradesSection = Pick<
  LiveQuotesMarketDataViewModel,
  | "tradeHistory" | "tradeRows" | "tradeDisplayRows" | "selectedTradeId" | "selectedTradeDetail" | "selectTrade"
  | "intraday" | "priceChart" | "tradesTableLabel" | "tradesTableCaption" | "tradesDetailPanelId"
  | "tradesDetailEmptyTitle" | "tradesDetailEmptyText" | "tradesState" | "tradesDescription"
>;

// One shared empty tape, so "no trades yet" keeps the same identity between builds.
const NO_TRADES: TradeDataResponse[] = [];

const panelSymbol = (activeSymbol: string | null) => activeSymbol ?? "selected symbol";

export function tradeCaptureTime(symbol: string | null, trades: LiveQuotesLoadState<TradesResponse>): string | undefined {
  const tape = trades.data;
  return !trades.error && tape && tape.symbol === symbol && Number.isFinite(Date.parse(tape.timestamp))
    ? tape.timestamp
    : undefined;
}

export function buildLiveQuotesQuoteSection({
  activeSymbol,
  quote,
  snapshotQuote,
  snapshotAt,
  emptyTapeAt,
  currentFrame,
  refreshing
}: {
  activeSymbol: string | null;
  quote: LiveQuotesLoadState<QuotesResponse>;
  snapshotQuote?: QuotesSnapshotItem;
  snapshotAt?: string;
  emptyTapeAt?: string;
  currentFrame?: boolean;
  refreshing: boolean;
}): LiveQuotesQuoteSection {
  const symbol = panelSymbol(activeSymbol);
  const poll = quote.data?.symbol === activeSymbol ? quote.data : null;
  const polled = poll?.quote?.symbol === activeSymbol ? poll.quote : null;
  const pushed = snapshotQuote?.symbol === activeSymbol ? snapshotQuote : null;
  const pushLater = Boolean(snapshotAt && isOlderSnapshot(poll?.timestamp, snapshotAt));
  const pollLater = Boolean(poll && snapshotAt && isOlderSnapshot(snapshotAt, poll.timestamp));
  let book = polled;
  if (pushed && !polled) {
    // A current stream frame can beat the first request. A background matrix
    // poll cannot certify the selected panel while its own request is pending.
    if (poll ? pushLater : currentFrame) book = pushed;
  } else if (pushed && polled) {
    // Unsequenced changes in price or venue can share the same exchange clock.
    // Break that tie by capture time only if no withdrawn side would reopen.
    const tie = pushLater && sameQuoteFeed(pushed, polled)
      && (pushed.bidPrice > 0) === (polled.bidPrice > 0)
      && (pushed.askPrice > 0) === (polled.askPrice > 0)
      && !isNewerPublication(polled, pushed);
    if (isNewerPublication(pushed, polled) || tie) book = pushed;
  }
  // The session changes on a trade correction even if the book is unchanged.
  // A null session from the later capture explicitly retires the earlier totals.
  const withSession = book && pushed && polled && snapshotAt && sameQuoteFeed(pushed, polled)
    ? { ...book, session: pollLater ? polled.session : pushed.session }
    : book;
  const quoteRow = withSession && emptyTapeAt && isOlderSnapshot(poll?.timestamp, emptyTapeAt)
      && isOlderSnapshot(snapshotAt, emptyTapeAt)
    ? { ...withSession, session: null }
    : withSession;

  return {
    quoteRow,
    preferPolledQuote: pollLater && book === polled,
    bboPanels: buildBboPanels(symbol, quoteRow),
    quoteMetrics: buildQuoteMetrics(quoteRow),
    sessionStats: buildLiveQuotesSessionStatsViewModel(symbol, quoteRow?.session ?? null),
    quoteState: buildPanelState({
      loading: refreshing && !quote.data && !quote.error,
      error: quote.error,
      ready: quoteRow !== null,
      emptyMessage: `No quote data available for ${symbol}.`,
      loadingMessage: `Loading quote data for ${symbol}…`
    })
  };
}

export function buildLiveQuotesDepthSection({
  activeSymbol,
  book,
  error,
  refreshing,
  selectedDepthLevelId,
  selectDepthLevel
}: {
  activeSymbol: string | null;
  book: OrderBookResponse | null;
  error: string | null;
  refreshing: boolean;
  selectedDepthLevelId: string | null;
  selectDepthLevel: (id: string) => void;
}): LiveQuotesDepthSection {
  const symbol = panelSymbol(activeSymbol);
  const bids = book?.bids ?? [];
  const asks = book?.asks ?? [];
  const maxDepthSize = Math.max(1, ...bids.map((level) => level.size), ...asks.map((level) => level.size));
  const depthDetailPanelId = "live-quotes-depth-level-detail";
  const baseBidLevels = bids.map((level) => buildDepthLevel(level, maxDepthSize, symbol, "Sell", depthDetailPanelId));
  const baseAskLevels = asks.map((level) => buildDepthLevel(level, maxDepthSize, symbol, "Buy", depthDetailPanelId));
  const allDepthLevels = [...baseBidLevels, ...baseAskLevels];
  const stableSelectedDepthLevelId = allDepthLevels.some((level) => level.id === selectedDepthLevelId)
    ? selectedDepthLevelId
    : allDepthLevels[0]?.id ?? null;
  const selectedDepthLevel = allDepthLevels.find((level) => level.id === stableSelectedDepthLevelId) ?? null;
  const markDepthLevelSelection = (level: LiveQuotesDepthLevelViewModel): LiveQuotesDepthLevelViewModel => ({
    ...level,
    expanded: level.id === stableSelectedDepthLevelId
  });

  return {
    orderbook: book,
    depthLadder: {
      bids: baseBidLevels.map(markDepthLevelSelection),
      asks: baseAskLevels.map(markDepthLevelSelection),
      selectedLevelId: stableSelectedDepthLevelId,
      selectedDetail: selectedDepthLevel ? buildDepthLevelDetail(selectedDepthLevel, book) : null,
      selectLevel: selectDepthLevel,
      detailPanelId: depthDetailPanelId,
      detailEmptyTitle: "No depth level selected",
      detailEmptyText: allDepthLevels.length > 0
        ? "Select a bid or ask level to inspect depth evidence."
        : `No depth levels are available for ${symbol}.`,
      tableLabel: `${symbol} order book depth ladder`,
      caption: `Select a bid or ask level for ${symbol} to seed the ticket and inspect venue, sequence, and depth evidence.`
    },
    stale: book?.isStale === true,
    orderbookState: buildPanelState({
      loading: refreshing && !book && !error,
      error,
      ready: allDepthLevels.length > 0,
      emptyMessage: `No depth data available for ${symbol}.`,
      loadingMessage: `Loading depth for ${symbol}…`
    }),
    orderbookDescription: `Top ${bids.length} bids / ${asks.length} asks`
  };
}

export function buildLiveQuotesTradesSection({
  activeSymbol,
  tradeHistory: loadedTrades,
  error,
  refreshing,
  selectedTradeId,
  selectTrade,
  tradeTableLimit
}: {
  activeSymbol: string | null;
  /** Null until a tape has loaded; an empty tape is an empty list. */
  tradeHistory: TradeDataResponse[] | null;
  error: string | null;
  refreshing: boolean;
  selectedTradeId: string | null;
  selectTrade: (id: string) => void;
  tradeTableLimit: number;
}): LiveQuotesTradesSection {
  const symbol = panelSymbol(activeSymbol);
  const tradeHistory = loadedTrades ?? NO_TRADES;
  const tradeRows = tradeHistory.slice(0, tradeTableLimit);
  const tradeDetailPanelId = "live-quotes-trade-detail";
  const baseTradeRows = tradeRows.map((trade) => buildTradeRow(trade, tradeDetailPanelId));
  const stableSelectedTradeId = tradeHistory.some((trade) => liveQuoteTradeId(trade) === selectedTradeId)
    ? selectedTradeId
    : baseTradeRows[0]?.id ?? null;
  const selectedTrade = tradeHistory.find((trade) => liveQuoteTradeId(trade) === stableSelectedTradeId) ?? null;
  const intraday = computeIntradayMetrics(tradeHistory);

  return {
    tradeHistory,
    tradeRows,
    tradeDisplayRows: baseTradeRows.map((row) => ({ ...row, expanded: row.id === stableSelectedTradeId })),
    selectedTradeId: stableSelectedTradeId,
    selectedTradeDetail: selectedTrade ? buildTradeDetail(selectedTrade) : null,
    selectTrade,
    intraday,
    priceChart: buildPriceChartViewModel(symbol, intraday, refreshing, error, selectTrade, tradeDetailPanelId),
    tradesTableLabel: `Recent ${symbol} trade prints`,
    tradesTableCaption: `Select a trade print for ${symbol} to inspect sequence, stream, and venue evidence.`,
    tradesDetailPanelId: tradeDetailPanelId,
    tradesDetailEmptyTitle: "No trade selected",
    tradesDetailEmptyText: tradeRows.length > 0
      ? "Select a trade print to inspect tape evidence."
      : `No recent trades for ${symbol}.`,
    tradesState: buildPanelState({
      loading: refreshing && !loadedTrades && !error,
      error,
      ready: tradeRows.length > 0,
      emptyMessage: `No recent trades for ${symbol}.`,
      loadingMessage: `Loading recent trades for ${symbol}…`
    }),
    tradesDescription: tradeRows.length > 0 ? `Last ${tradeRows.length} prints` : "Recent prints"
  };
}

export function composeLiveQuotesMarketViewModel(
  activeSymbol: string | null,
  quote: LiveQuotesQuoteSection,
  depth: LiveQuotesDepthSection,
  trades: LiveQuotesTradesSection,
  tradeHistoryAt?: string
): LiveQuotesMarketDataViewModel {
  return {
    activeSymbol,
    tradeHistoryAt,
    ...quote,
    ...depth,
    ...trades,
    venueLabel: quote.quoteRow ? quoteVenue(quote.quoteRow) : depth.orderbook?.venue ?? null,
    lastUpdateLabel: formatMarketTime(quote.quoteRow?.timestamp ?? depth.orderbook?.timestamp ?? null)
  };
}

export function buildLiveQuotesMarketViewModel({
  activeSymbol,
  quote,
  snapshotQuote,
  snapshotAt,
  currentFrame,
  trades,
  orderbook,
  refreshing,
  selectedTradeId = null,
  selectTrade = () => {},
  selectedDepthLevelId = null,
  selectDepthLevel = () => {},
  tradeTableLimit
}: {
  activeSymbol: string | null;
  quote: LiveQuotesLoadState<QuotesResponse>;
  snapshotQuote?: QuotesSnapshotItem;
  snapshotAt?: string;
  currentFrame?: boolean;
  trades: LiveQuotesLoadState<TradesResponse>;
  orderbook: LiveQuotesLoadState<OrderBookResponse>;
  refreshing: boolean;
  selectedTradeId?: string | null;
  selectTrade?: (id: string) => void;
  selectedDepthLevelId?: string | null;
  selectDepthLevel?: (id: string) => void;
  tradeTableLimit: number;
}): LiveQuotesMarketDataViewModel {
  const tradeHistoryAt = tradeCaptureTime(activeSymbol, trades);
  return composeLiveQuotesMarketViewModel(
    activeSymbol,
    buildLiveQuotesQuoteSection({
      activeSymbol, quote, snapshotQuote, snapshotAt, currentFrame, refreshing,
      emptyTapeAt: trades.data?.trades.length === 0 ? tradeHistoryAt : undefined
    }),
    buildLiveQuotesDepthSection({
      activeSymbol, book: orderbook.data, error: orderbook.error, refreshing, selectedDepthLevelId, selectDepthLevel
    }),
    buildLiveQuotesTradesSection({
      activeSymbol, tradeHistory: trades.data?.trades ?? null, error: trades.error, refreshing, selectedTradeId, selectTrade, tradeTableLimit
    }),
    tradeHistoryAt
  );
}

export function computeIntradayMetrics(trades: readonly TradeDataResponse[]): IntradayMetrics {
  if (trades.length === 0) {
    return {
      count: 0,
      open: null,
      last: null,
      high: null,
      low: null,
      vwap: null,
      volume: 0,
      change: null,
      changePct: null,
      windowStart: null,
      windowEnd: null,
      series: []
    };
  }

  const chronological = [...trades].reverse();
  const series: IntradayMetrics["series"] = [];
  let high = -Infinity;
  let low = Infinity;
  const sizes: number[] = [];
  let pxVolume = 0;
  for (const trade of chronological) {
    const price = Number(trade.price);
    const size = Number(trade.exactSize ?? trade.size);
    if (!Number.isFinite(price) || price <= 0) continue;
    const ts = new Date(trade.timestamp).getTime();
    if (Number.isFinite(ts)) {
      series.push({ ts, price, trade });
    }
    if (price > high) high = price;
    if (price < low) low = price;
    if (Number.isFinite(size) && size > 0) {
      sizes.push(size);
      pxVolume += size * price;
    }
  }

  const open = series[0]?.price ?? null;
  const last = series[series.length - 1]?.price ?? null;
  const change = open !== null && last !== null ? last - open : null;
  const changePct = change !== null && open !== null && open !== 0 ? (change / open) * 100 : null;
  const volume = sumAmounts(sizes);
  const vwap = volume > 0 ? pxVolume / volume : null;

  return {
    count: chronological.length,
    open,
    last,
    high: Number.isFinite(high) ? high : null,
    low: Number.isFinite(low) ? low : null,
    vwap,
    volume,
    change,
    changePct,
    windowStart: chronological[0]?.timestamp ?? null,
    windowEnd: chronological[chronological.length - 1]?.timestamp ?? null,
    series
  };
}

/** A market-data instant to the millisecond in the display zone, e.g. "May 8, 2026, 15:00:00.123 UTC". */
export function formatMarketTime(iso: string | null | undefined): string {
  if (!iso) return LIVE_QUOTES_EMPTY_VALUE;
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return LIVE_QUOTES_EMPTY_VALUE;
  return formatTimestamp(date, { precision: "millisecond" });
}

export function buildLiveQuotesSessionStatsViewModel(
  symbol: string,
  session: SessionStatsDto | null | undefined
): LiveQuotesSessionStatsViewModel | null {
  if (!session) {
    return null;
  }

  const changeTone: LiveQuotesSessionStatsViewModel["changeTone"] = session.change > 0
    ? "positive"
    : session.change < 0
      ? "negative"
      : "default";
  const changeLabel = `${formatChange(session.change, symbol)} (${formatChangePct(session.changePercent)})`;
  const volumeLabel = formatVolume(session.volume);

  return {
    id: "live-quotes-session-stats",
    ariaLabel: `${symbol} session statistics`,
    descriptionId: "live-quotes-session-stats-description",
    description: `Session ${session.sessionDate} trades from ${formatMarketTime(session.firstTradeAt)} to ${formatMarketTime(session.lastTradeAt)}. Provider bars may use different trades for prices and VWAP.`,
    periodLabel: "Observed trades",
    dateLabel: `Session ${session.sessionDate}`,
    changeLabel,
    changeAriaLabel: `Session change ${changeLabel}`,
    changeTone,
    stats: [
      { id: "open", label: "Open", value: formatMarketPrice(session.open, symbol) },
      { id: "high", label: "High", value: formatMarketPrice(session.high, symbol) },
      { id: "low", label: "Low", value: formatMarketPrice(session.low, symbol) },
      { id: "vwap", label: "VWAP", value: formatMarketPrice(session.vwap, symbol) },
      { id: "volume", label: "Volume", value: volumeLabel }
    ]
  };
}

function buildDepthLevel(
  level: OrderBookLevelDto,
  maxSize: number,
  symbol: string,
  seedSide: "Buy" | "Sell",
  detailPanelId: string
): LiveQuotesDepthLevelViewModel {
  const priceLabel = formatMarketPrice(level.price, symbol);
  const side = level.side.toLowerCase() === "ask" ? "ask" : "bid";
  const sideLabel = side === "ask" ? "Ask" : "Bid";
  return {
    id: `${level.side.toLowerCase()}-${level.level}`,
    side,
    sideLabel,
    level: level.level,
    price: level.price,
    priceLabel,
    sizeLabel: formatMarketSize(level.size),
    barWidth: `${(level.size / maxSize) * 100}%`,
    seedLabel: `${seedSide} ${symbol} at ${priceLabel}`,
    selectLabel: `Inspect ${symbol} ${sideLabel.toLowerCase()} level ${level.level} at ${priceLabel}; ${seedSide} ${symbol} at ${priceLabel}`,
    detailPanelId,
    expanded: false,
    tone: side === "bid" ? "positive" : "negative"
  };
}

function buildDepthLevelDetail(
  level: LiveQuotesDepthLevelViewModel,
  orderbook: OrderBookResponse | null
): LiveQuotesDepthLevelDetailViewModel {
  const venueLabel = orderbook?.venue ?? "Unreported";
  const streamLabel = orderbook?.streamId ?? "Unreported";
  const sequenceLabel = orderbook ? formatMarketSize(orderbook.sequenceNumber) : LIVE_QUOTES_EMPTY_VALUE;
  const timestampLabel = formatMarketTime(orderbook?.timestamp ?? null);
  const marketStateLabel = orderbook?.marketState ?? "Unreported";
  const imbalanceLabel = orderbook?.imbalance === null || orderbook?.imbalance === undefined
    ? LIVE_QUOTES_EMPTY_VALUE
    : formatChange(orderbook.imbalance);
  const midLabel = formatMarketPrice(orderbook?.midPrice, orderbook?.symbol);

  return {
    id: level.id,
    eyebrow: "Selected depth level",
    title: `${level.sideLabel} level ${level.level} @ ${level.priceLabel}`,
    subtitle: `${venueLabel} · ${marketStateLabel}`,
    description: `${level.sizeLabel} shares are visible at ${level.priceLabel}. Selecting this level seeds a ${level.side === "bid" ? "sell" : "buy"} limit ticket.`,
    statusLabel: level.sideLabel,
    statusBadgeVariant: level.side === "bid" ? "success" : "warning",
    ariaLabel: `${level.sideLabel} level ${level.level} detail`,
    fields: [
      { label: "Price", value: level.priceLabel },
      { label: "Size", value: level.sizeLabel },
      { label: "Level", value: String(level.level) },
      { label: "Venue", value: venueLabel },
      { label: "Sequence", value: sequenceLabel },
      { label: "Stream", value: streamLabel },
      { label: "Mid", value: midLabel },
      { label: "Imbalance", value: imbalanceLabel },
      { label: "Timestamp", value: timestampLabel }
    ]
  };
}

function buildTradeRow(trade: TradeDataResponse, detailPanelId: string): LiveQuotesTradeRowViewModel {
  const aggressor = trade.aggressor?.toLowerCase();
  const id = liveQuoteTradeId(trade);
  const priceLabel = formatMarketPrice(trade.price, trade.symbol);
  const sizeLabel = formatMarketSize(trade.exactSize ?? trade.size);
  const aggressorLabel = trade.aggressor || "Unreported";
  const venueLabel = tradeVenueLabel(trade);
  const sourceTime = tradeSourceTime(trade);
  const print = tradePrintLabel(trade);
  const reported = isOffExchangeReport(trade);
  const evidence = [reported ? venueLabel : null,
    sourceTime !== trade.timestamp ? sourceTime : null].filter(Boolean);
  return {
    id,
    timeLabel: formatMarketTime(trade.timestamp),
    priceLabel,
    sizeLabel,
    aggressorLabel,
    aggressorTone: aggressor === "buy" ? "positive" : aggressor === "sell" ? "negative" : "muted",
    venueLabel,
    detailPanelId,
    expanded: false,
    ariaLabel: `${trade.symbol} trade ${print}: ${sizeLabel} ${tradeQuantityUnit(trade)} at ${priceLabel}, ${aggressorLabel} aggressor, ${reported ? "reported by" : "venue"} ${venueLabel}`,
    selectAriaLabel: [`Inspect ${trade.symbol} trade ${print} at ${priceLabel}`, ...evidence].join(" · ")
  };
}

function buildTradeDetail(trade: TradeDataResponse): LiveQuotesTradeDetailViewModel {
  const sourceTime = tradeSourceTime(trade);
  const print = tradePrintLabel(trade);
  const aggressor = trade.aggressor?.toLowerCase();
  const aggressorLabel = trade.aggressor || "Unreported";
  const venueLabel = tradeVenueLabel(trade);
  const streamLabel = trade.streamId ?? "Unreported";
  const priceLabel = formatMarketPrice(trade.price, trade.symbol);
  const sizeLabel = formatMarketSize(trade.exactSize ?? trade.size);
  const statusBadgeVariant: LiveQuotesTradeDetailViewModel["statusBadgeVariant"] =
    aggressor === "buy"
      ? "success"
      : aggressor === "sell"
        ? "warning"
        : "outline";

  return {
    id: liveQuoteTradeId(trade),
    eyebrow: "Selected trade",
    title: `${trade.symbol} print ${print}`,
    subtitle: `${formatMarketTime(trade.timestamp)} · ${venueLabel}`,
    description: `${sizeLabel} ${tradeQuantityUnit(trade)} printed at ${priceLabel}. Aggressor: ${aggressorLabel}.`,
    statusLabel: aggressorLabel,
    statusBadgeVariant,
    ariaLabel: `${trade.symbol} trade ${print} detail`,
    fields: [
      { label: "Price", value: priceLabel },
      { label: "Size", value: sizeLabel },
      { label: "Sequence", value: tradeSequence(trade) ?? LIVE_QUOTES_EMPTY_VALUE },
      { label: "Stream", value: streamLabel },
      { label: isOffExchangeReport(trade) ? "Reported by" : "Venue", value: venueLabel },
      { label: "Timestamp", value: formatMarketTime(trade.timestamp) },
      ...(trade.origin?.tradeId ? [{ label: "Trade ID", value: trade.origin.tradeId }] : []),
      ...(sourceTime !== trade.timestamp ? [{ label: "Source time", value: sourceTime }] : [])
    ]
  };
}

function buildPriceChartViewModel(
  symbol: string,
  metrics: IntradayMetrics,
  loading: boolean,
  error: string | null,
  selectTrade: (id: string) => void,
  tradeDetailPanelId: string
): LiveQuotesPriceChartViewModel {
  const changeTone: LiveQuotesPriceChartViewModel["changeTone"] = metrics.change === null
    ? "default"
    : metrics.change > 0
      ? "positive"
      : metrics.change < 0
        ? "negative"
        : "default";
  const statusMessage = error && metrics.count === 0
    ? error
    : metrics.count === 0
      ? loading
        ? `Waiting for prints from ${symbol}…`
        : `No recent prints available for ${symbol}.`
      : null;
  const ariaLabel = `Recent ${symbol} trade prices, ranging from ${formatMarketPrice(metrics.low, symbol)} to ${formatMarketPrice(metrics.high, symbol)}.`;
  const strokeToken = chartStrokeTokenForTone(changeTone);
  // The selected book can switch feeds before its first corresponding trade.
  // Identify the tape by its own prints, never by the current quote.
  const feeds = new Set(metrics.series.map(({ trade }) => trade.origin?.feed));
  const feed = feeds.size > 1 ? "Multiple feeds" : metrics.series[0]?.trade.origin?.feed;
  const tape = feed === "delayed_sip" ? "Delayed SIP"
    : feed?.endsWith(":delayed") ? `Delayed ${feed.split(":")[0]}`
      : feed;

  return {
    title: `${symbol} prints ${formatWindowSpan(metrics.windowStart, metrics.windowEnd)}`,
    description: `${tape ? `${tape} · ` : ""}Last ${metrics.count} prints. Prices and VWAP use the observed trades. Provider bars may apply different filters.`,
    lastPriceLabel: formatMarketPrice(metrics.last, symbol),
    changeLabel: `${formatChange(metrics.change, symbol)} (${formatChangePct(metrics.changePct)})`,
    changeTone,
    strokeTone: changeTone,
    strokeToken,
    statusMessage,
    statusRole: error && metrics.count === 0 ? "alert" : "status",
    stats: [
      { id: "open", label: "Open", value: formatMarketPrice(metrics.open, symbol) },
      { id: "high", label: "High", value: formatMarketPrice(metrics.high, symbol) },
      { id: "low", label: "Low", value: formatMarketPrice(metrics.low, symbol) },
      { id: "vwap", label: "VWAP", value: formatMarketPrice(metrics.vwap, symbol) },
      { id: "volume", label: "Volume", value: formatVolume(metrics.volume) }
    ],
    ariaLabel,
    sparkline: buildPriceSparklineViewModel(metrics, strokeToken, ariaLabel, selectTrade, tradeDetailPanelId)
  };
}

export function buildPriceSparklineViewModel(
  metrics: IntradayMetrics,
  strokeToken: string,
  ariaLabel: string,
  selectTrade?: (id: string) => void,
  tradeDetailPanelId?: string
): LiveQuotesSparklineViewModel | null {
  const width = 800;
  const height = 180;
  const padX = 8;
  const padY = 14;
  const { series, high, low } = metrics;

  if (series.length === 0 || high === null || low === null) {
    return null;
  }

  const minTs = series[0]!.ts;
  const maxTs = series[series.length - 1]!.ts;
  const tsSpan = Math.max(1, maxTs - minTs);
  const symbol = series[0]!.trade.symbol;
  const priceSpan = symbol.includes("/")
    ? Math.max(high - low, high * 0.000001, Number.MIN_VALUE)
    : Math.max(high - low, high * 0.0005, 0.01);
  const xFor = (ts: number) => padX + ((ts - minTs) / tsSpan) * (width - padX * 2);
  const yFor = (price: number) => padY + (1 - (price - low) / priceSpan) * (height - padY * 2);
  const pointFor = (point: { ts: number; price: number }): LiveQuotesSparklinePointViewModel => ({
    x: formatFixed(xFor(point.ts), 2),
    y: formatFixed(yFor(point.price), 2)
  });
  const points = series.map(pointFor);
  const observations = series.map(({ trade, price }, index) => ({
    ...points[index]!,
    ...liveTradeChartEvidence(trade, price, selectTrade, tradeDetailPanelId)
  }));
  const lastPoint = points[points.length - 1]!;
  const baseY = formatFixed(height - padY, 2);
  const areaSegments = [`M ${points[0]!.x} ${baseY}`];

  for (const point of points) {
    areaSegments.push(`L ${point.x} ${point.y}`);
  }
  areaSegments.push(`L ${lastPoint.x} ${baseY} Z`);

  return {
    viewBox: `0 0 ${width} ${height}`,
    points: points.map((point) => `${point.x},${point.y}`).join(" "),
    areaPath: areaSegments.join(" "),
    lastPoint,
    guideStartX: formatFixed(padX, 2),
    guideEndX: formatFixed(width - padX, 2),
    highGuideY: formatFixed(yFor(high), 2),
    lowGuideY: formatFixed(yFor(low), 2),
    labelX: formatFixed(width - padX, 2),
    highLabelY: formatFixed(Math.max(yFor(high) - 4, 12), 2),
    lowLabelY: formatFixed(Math.min(yFor(low) + 12, height - 4), 2),
    highLabel: formatMarketPrice(high, symbol),
    lowLabel: formatMarketPrice(low, symbol),
    strokeToken,
    ariaLabel,
    observations: [
      ...observations,
      ...(["high", "low"] as const).map((key) => {
        const value = key === "high" ? high : low;
        const source = observations.find((point) => point.values[0]?.value === value);
        return {
          ...source,
          id: `trade-${key}:${series[0]!.trade.symbol}`,
          label: `Recent trade ${key}`,
          x: formatFixed(width - padX, 2),
          y: formatFixed(yFor(value), 2),
          values: [{ series: `Trade ${key}`, value, unit: "Price per unit (currency unreported)", basis: `Window ${key} across buffered trade prices.` }]
        };
      })
    ],
    latestIndex: observations.length - 1
  };
}

function chartStrokeTokenForTone(tone: LiveQuotesPriceChartViewModel["strokeTone"]): string {
  switch (tone) {
    case "positive":
      return "var(--chart-up)";
    case "negative":
      return "var(--chart-dn)";
    default:
      return "var(--chart-bench)";
  }
}

export function buildPanelState({
  loading,
  error,
  ready,
  emptyMessage,
  loadingMessage
}: {
  loading: boolean;
  error: string | null;
  ready: boolean;
  emptyMessage: string;
  loadingMessage: string;
}): LiveQuotesPanelState {
  if (loading && !ready) {
    return {
      status: "loading",
      message: loadingMessage,
      role: "status",
      toneClass: "border-primary/25 bg-primary/10 text-primary",
      showData: false
    };
  }

  if (error && ready) {
    return {
      status: "warning",
      message: error,
      role: "alert",
      toneClass: "border-warning/35 bg-warning/10 text-warning",
      showData: true
    };
  }

  if (error) {
    return {
      status: "error",
      message: error,
      role: "alert",
      toneClass: "border-danger/30 bg-danger/10 text-danger",
      showData: false
    };
  }

  if (!ready) {
    return {
      status: "empty",
      message: emptyMessage,
      role: "status",
      toneClass: "border-border/70 bg-secondary/25 text-muted-foreground",
      showData: false
    };
  }

  return {
    status: "ready",
    message: null,
    role: "status",
    toneClass: "border-success/30 bg-success/10 text-success",
    showData: true
  };
}

export function formatChange(value: number | null, symbol?: string): string {
  if (value === null || !Number.isFinite(value)) return LIVE_QUOTES_EMPTY_VALUE;
  const sign = value > 0 ? "+" : value < 0 ? "" : "";
  return `${sign}${formatMarketPrice(value, symbol)}`;
}

export function formatChangePct(value: number | null): string {
  if (value === null || !Number.isFinite(value)) return LIVE_QUOTES_EMPTY_VALUE;
  const sign = value > 0 ? "+" : value < 0 ? "" : "";
  return `${sign}${formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}%`;
}

function formatVolume(value: number): string {
  if (!Number.isFinite(value) || value <= 0) return LIVE_QUOTES_EMPTY_VALUE;
  if (value >= 1_000_000) return `${formatDecimal(value / 1_000_000, 2)}M`;
  if (value >= 1_000) return `${formatDecimal(value / 1_000, 1)}K`;
  return formatMarketSize(value);
}

function formatWindowSpan(startIso: string | null, endIso: string | null): string {
  if (!startIso || !endIso) return "Waiting for prints";
  const start = new Date(startIso).getTime();
  const end = new Date(endIso).getTime();
  if (!Number.isFinite(start) || !Number.isFinite(end) || end < start) return "Waiting for prints";
  const seconds = Math.max(1, Math.round((end - start) / 1000));
  if (seconds < 60) return `over ${seconds}s`;
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `over ${minutes}m`;
  const hours = Math.round(minutes / 60);
  return `over ${hours}h`;
}
