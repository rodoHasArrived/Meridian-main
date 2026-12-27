import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { ApiRequestOptions } from "@/lib/api";
import { describeApiError, isAbortError, type ApiErrorDisplay } from "@/lib/api-errors";
import { useQuotesStream } from "@/hooks/use-quotes-stream";
import { isOlderSnapshot, quoteFeedLabel, retainLatestQuote } from "@/lib/quote-publication";
import { useVisibleInterval } from "@/hooks/use-visible-interval";
import { isIsoDate } from "@/lib/reporting-periods";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import { formatRelativeAge as formatRelative } from "@/lib/time";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import type { MetricSnapshot, QuotesSnapshotItem, QuotesSnapshotResponse, SymbolRecord, SymbolStatistics } from "@/types";
import { formatCount as formatCountValue, formatDecimal, formatNumber, VALUE_STATE_LABELS } from "@/lib/format";

export type WatchlistBadgeVariant = "default" | "outline" | "success" | "warning" | "danger" | "paper" | "live" | "research";
export type WatchlistListState = "loading" | "error" | "empty" | "ready";
export type WatchlistPriceTone = "default" | "success" | "danger";
export type WatchlistQuoteStatusTone = "default" | "warning" | "danger";
export type WatchlistDetailFieldTone = "default" | "success" | "warning" | "danger" | "muted";
export type WatchlistSortColumn =
  | "symbol"
  | "status"
  | "last"
  | "change-percent"
  | "spread"
  | "quote-age";
export type WatchlistSortDirection = "asc" | "desc";

export interface WatchlistSortState {
  columnId: WatchlistSortColumn;
  direction: WatchlistSortDirection;
}

const DEFAULT_SORT: WatchlistSortState = { columnId: "symbol", direction: "asc" };
const STATUS_RANK: Record<SymbolRecord["status"], number> = {
  Error: 0,
  Active: 1,
  Monitored: 2,
  Archived: 3
};

const QUOTE_POLL_INTERVAL_MS = 2000;
export const WATCHLIST_SNAPSHOT_FRESHNESS_BUDGET_MS = 2 * QUOTE_POLL_INTERVAL_MS;
const QUOTE_STALE_THRESHOLD_MS = 15_000;
// The provider returns DateTimeOffset. A local datetime alone cannot establish observation age.
const QUOTE_INSTANT = /^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-](?:0\d|1[0-3]):[0-5]\d|[+-]14:00)$/;
export const WATCHLIST_EMPTY_VALUE = VALUE_STATE_LABELS.unavailable;
export const WATCHLIST_NO_QUOTE_LABEL = "No quote";
const EMPTY_MARKET_LABEL = "Empty market";

export interface WatchlistApi {
  getSymbols: (options?: ApiRequestOptions) => Promise<SymbolRecord[]>;
  getSymbolsStatistics: (options?: ApiRequestOptions) => Promise<SymbolStatistics>;
  getLiveQuotesSnapshot: (symbols?: readonly string[], options?: ApiRequestOptions) => Promise<WatchlistQuoteSnapshot>;
  addSymbol: (symbol: string) => Promise<{ success: boolean; symbol: string }>;
  bulkAddSymbols: (symbols: string[]) => Promise<{ added: number; skipped: number; errors: string[] }>;
  removeSymbol: (symbol: string) => Promise<{ success: boolean; symbol: string }>;
}

export interface WatchlistSubmitFeedback {
  tone: "success" | "warning" | "danger";
  message: string;
  details?: string[];
  providerSetupHandoff?: WatchlistProviderSetupHandoff;
  nextActionHandoff?: WatchlistRouteHandoff;
}

export interface WatchlistRouteHandoff {
  href: string;
  label: string;
  ariaLabel: string;
  detail: string;
}

export type WatchlistProviderSetupHandoff = WatchlistRouteHandoff;

export interface WatchlistRowViewModel {
  symbol: string;
  status: SymbolRecord["status"];
  statusVariant: WatchlistBadgeVariant;
  providerLabel: string;
  lastEventLabel: string;
  eventCountLabel: string;
  historyLabel: string;
  hasHistoricalData: boolean;
  bidLabel: string;
  askLabel: string;
  lastPriceLabel: string;
  changeLabel: string;
  changePercentLabel: string;
  dayRangeLabel: string;
  spreadLabel: string;
  quoteAgeLabel: string;
  hasQuote: boolean;
  quoteStale: boolean;
  lastTone: WatchlistPriceTone;
  changeTone: WatchlistDetailFieldTone;
  isRemoving: boolean;
  quoteHref: string;
  quoteAriaLabel: string;
  inspectLabel: string;
  inspectAriaLabel: string;
  removeLabel: string;
  removeAriaLabel: string;
  removeButtonVariant: "outline" | "destructive";
  removeStatusId: string | null;
  removeStatusLabel: string | null;
  removeStatusTone: "warning" | "danger";
  removeDisabledReason: string | null;
  rowSelectAriaLabel: string;
  ariaLabel: string;
  /** Numeric sort key for last price; null when the row has no live quote. */
  lastPriceValue: number | null;
  /** Numeric sort key for absolute day change; null when no session is available. */
  changeValue: number | null;
  /** Numeric sort key for day change percent; null when no session is available. */
  changePercentValue: number | null;
  /** Numeric sort key for bid/ask spread; null when no live quote. */
  spreadValue: number | null;
  /** Numeric sort key for quote age in milliseconds; null when no live quote. */
  quoteAgeMs: number | null;
}

export interface WatchlistQuoteRefreshCommandState {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
}

export interface WatchlistStarterPackCommandState {
  id: string;
  label: string;
  symbols: string[];
  symbolsLabel: string;
  ariaLabel: string;
  busyLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
}

export interface WatchlistAddSymbolFieldViewModel {
  id: string;
  label: string;
  placeholder: string;
  helperId: string;
  helperText: string;
  feedbackId: string;
  feedbackRole: "status" | "alert";
  describedBy: string;
  invalid: boolean;
  errorMessageId: string | undefined;
  disabled: boolean;
}

export interface WatchlistSelectedDetailField {
  label: string;
  value: string;
  tone: WatchlistDetailFieldTone;
}

export interface WatchlistSelectedDetail {
  symbol: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusVariant: WatchlistBadgeVariant;
  statusAriaLabel: string;
  regionLabel: string;
  quoteActionLabel: string;
  quoteActionHref: string;
  quoteActionAriaLabel: string;
  fields: WatchlistSelectedDetailField[];
}

export interface WatchlistFilterCommandState {
  label: string;
  ariaLabel: string;
  pressed: boolean;
  disabled: boolean;
  disabledReason: string | null;
  hiddenCount: number;
}

export interface WatchlistListRetryCommandState {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
  busy: boolean;
}

export interface WatchlistScreenViewModel {
  pendingSymbol: string;
  setPendingSymbol: (value: string) => void;
  refreshing: boolean;
  submitting: boolean;
  submitError: string | null;
  submitFeedback: WatchlistSubmitFeedback | null;
  loadError: ApiErrorDisplay | null;
  stats: MetricSnapshot[];
  rows: WatchlistRowViewModel[];
  sort: WatchlistSortState;
  toggleSort: (columnId: WatchlistSortColumn) => void;
  hideStale: boolean;
  setHideStale: (value: boolean) => void;
  staleFilterCommand: WatchlistFilterCommandState;
  listRetryCommand: WatchlistListRetryCommandState;
  listState: WatchlistListState;
  listDescription: string;
  tableLabel: string;
  tableCaption: string;
  formLabel: string;
  addSymbolField: WatchlistAddSymbolFieldViewModel;
  inputId: string;
  inputPlaceholder: string;
  inputHelpId: string;
  inputHelpText: string;
  addButtonLabel: string;
  addButtonAriaLabel: string;
  addDisabled: boolean;
  addDisabledReason: string | null;
  toolbarItems: Array<{ id: string; label: string; value: string; active?: boolean }>;
  quoteStatusLabel: string;
  quoteStatusTone: WatchlistQuoteStatusTone;
  quoteStatusDetails: string[];
  snapshotReceivedAt: string | null;
  oldestQuoteTimestamp: string | null;
  quoteClock: number;
  quoteFreshnessError: string | null;
  quoteStreamHealthy: boolean;
  quoteProviderSetupHandoff: WatchlistProviderSetupHandoff | null;
  quoteRefreshCommand: WatchlistQuoteRefreshCommandState;
  starterPackGroupLabel: string;
  starterPackEyebrow: string;
  starterPacks: WatchlistStarterPackCommandState[];
  selectedSymbol: string | null;
  selectedRowId: string | null;
  selectedDetail: WatchlistSelectedDetail | null;
  detailPanelId: string;
  detailPanelTitle: string;
  detailPanelDescription: string;
  detailPanelEmptyText: string;
  detailPanelAriaLabel: string;
  selectSymbol: (symbol: string) => void;
  refresh: () => Promise<void>;
  refreshQuotes: () => Promise<void>;
  addPendingSymbol: (event?: { preventDefault: () => void }) => Promise<void>;
  applyStarterPack: (id: string) => Promise<void>;
  removeSymbol: (symbol: string) => Promise<void>;
}

export const WATCHLIST_STARTER_PACKS: Array<{ id: string; label: string; symbols: string[] }> = [
  { id: "us-core", label: "US core", symbols: ["SPY", "QQQ", "AAPL", "MSFT"] },
  { id: "risk-pulse", label: "Risk pulse", symbols: ["TLT", "GLD", "USO", "VIXY"] },
  { id: "income", label: "Income", symbols: ["HYG", "LQD", "VNQ", "SCHD"] }
];

function hasSymbol(item: { symbol: string } | null): boolean {
  return typeof item?.symbol === "string" && item.symbol.trim().length > 0;
}

type WatchlistQuoteSnapshot = Pick<QuotesSnapshotResponse, "quotes"> & { timestamp?: string };

function hasQuoteRows(snapshot: WatchlistQuoteSnapshot | null): snapshot is WatchlistQuoteSnapshot {
  return Array.isArray(snapshot?.quotes) && snapshot.quotes.every((quote) => hasSymbol(quote)
    && Number.isFinite(quote.bidPrice) && Number.isFinite(quote.bidSize)
    && Number.isFinite(quote.askPrice) && Number.isFinite(quote.askSize));
}

export function useWatchlistScreenViewModel(api: WatchlistApi): WatchlistScreenViewModel {
  const [symbols, setSymbols] = useState<SymbolRecord[] | null>(null);
  const [stats, setStats] = useState<SymbolStatistics | null>(null);
  const [loadError, setLoadError] = useState<ApiErrorDisplay | null>(null);
  const [refreshing, setRefreshing] = useState(false);
  const [pendingSymbol, setPendingSymbol] = useState("");
  const [submitting, setSubmitting] = useState(false);
  const [submitFeedback, setSubmitFeedback] = useState<WatchlistSubmitFeedback | null>(null);
  const [removing, setRemoving] = useState<Record<string, boolean>>({});
  const lastSnapshotAt = useRef<string | undefined>(undefined);
  const [quotes, setQuotes] = useState<Record<string, QuotesSnapshotItem>>({});
  const [quoteError, setQuoteError] = useState<ApiErrorDisplay | null>(null);
  const [quoteFetchedAt, setQuoteFetchedAt] = useState<number | null>(null);
  const [quoteClock, setQuoteClock] = useState(Date.now);
  const [quoteRefreshing, setQuoteRefreshing] = useState(false);
  const [activeStarterPackId, setActiveStarterPackId] = useState<string | null>(null);
  const [selectedSymbol, setSelectedSymbol] = useState<string | null>(null);
  const [pendingRemoveSymbol, setPendingRemoveSymbol] = useState<string | null>(null);
  const [sort, setSort] = useState<WatchlistSortState>(DEFAULT_SORT);
  const [hideStale, setHideStale] = useState(false);
  const mountedRef = useRef(true);
  const refreshRevisionRef = useRef(0);
  const refreshAbortRef = useRef<AbortController | null>(null);
  const currentQuoteSymbolsKeyRef = useRef("");
  const quoteAbortRef = useRef<AbortController | null>(null);
  const previousMidRef = useRef<Record<string, number>>({});
  const pendingQuoteSymbolsRef = useRef<readonly string[] | null>(null);

  const cancelQuoteRequest = useCallback(() => {
    quoteAbortRef.current?.abort();
    quoteAbortRef.current = null;
    pendingQuoteSymbolsRef.current = null;
    setQuoteRefreshing(false);
  }, []);

  useEffect(() => {
    mountedRef.current = true;

    return () => {
      mountedRef.current = false;
      refreshRevisionRef.current += 1;
      refreshAbortRef.current?.abort();
      quoteAbortRef.current?.abort();
      currentQuoteSymbolsKeyRef.current = "";
      pendingQuoteSymbolsRef.current = null;
    };
  }, []);

  const refresh = useCallback(async () => {
    refreshAbortRef.current?.abort();
    const revision = refreshRevisionRef.current + 1;
    refreshRevisionRef.current = revision;
    const controller = new AbortController();
    refreshAbortRef.current = controller;
    setRefreshing(true);
    try {
      const [symbolResult, statsResult] = await Promise.allSettled([
        api.getSymbols({ signal: controller.signal, allowDevelopmentFallback: false }),
        api.getSymbolsStatistics({ signal: controller.signal, allowDevelopmentFallback: false })
      ]);

      if (!mountedRef.current || refreshRevisionRef.current !== revision) {
        return;
      }

      if (symbolResult.status === "fulfilled") {
        if (!Array.isArray(symbolResult.value) || !symbolResult.value.every(hasSymbol)) {
          setLoadError({ summary: "The symbol list is invalid. Retry the watchlist.", details: [] });
          return;
        }
        const nextKey = buildQuoteSymbolsKey(symbolResult.value.map((symbol) => symbol.symbol));
        if (currentQuoteSymbolsKeyRef.current !== nextKey) {
          // Invalidate the old snapshot in the same render that changes subscriptions.
          currentQuoteSymbolsKeyRef.current = nextKey;
          cancelQuoteRequest();
          lastSnapshotAt.current = undefined;
          setQuotes({});
          setQuoteError(null);
          setQuoteFetchedAt(null);
          previousMidRef.current = {};
        }
        setSymbols(symbolResult.value);
        setLoadError(null);
      } else if (!isAbortError(symbolResult.reason)) {
        setLoadError(buildWatchlistErrorDisplay(symbolResult.reason, "Failed to load symbols"));
      }

      if (statsResult.status === "fulfilled") {
        setStats(statsResult.value);
      }
    } finally {
      if (refreshAbortRef.current === controller) {
        refreshAbortRef.current = null;
      }
      if (mountedRef.current && refreshRevisionRef.current === revision) {
        setRefreshing(false);
      }
    }
  }, [api.getSymbols, api.getSymbolsStatistics, cancelQuoteRequest]);

  useEffect(() => {
    void refresh();
  }, [refresh]);
  // The header Refresh re-reads the symbol list; the list error state keeps its own Retry.
  useOnGlobalRefresh(refresh);

  const addPendingSymbol = useCallback(async (event?: { preventDefault: () => void }) => {
    event?.preventDefault();
    const nextSymbols = parseWatchlistSymbols(pendingSymbol);

    if (nextSymbols.length === 0 || submitting) {
      return;
    }

    setPendingRemoveSymbol(null);
    setSubmitting(true);
    setSubmitFeedback(null);
    try {
      if (nextSymbols.length === 1) {
        const [next] = nextSymbols;
        const result = await api.addSymbol(next);
        if (!mountedRef.current) {
          return;
        }

        if (!result.success) {
          setSubmitFeedback({
            tone: "danger",
            message: `Could not add ${next}.`,
            providerSetupHandoff: buildProviderSetupHandoff("single-symbol-add")
          });
          return;
        }

        setSubmitFeedback({
          tone: "success",
          message: `Added ${next} to the watchlist.`,
          nextActionHandoff: buildLiveQuoteHandoff([next], "single-symbol-add")
        });
        setPendingSymbol("");
        await refresh();
      } else {
        const result = await api.bulkAddSymbols(nextSymbols);
        if (!mountedRef.current) {
          return;
        }

        setSubmitFeedback(buildBulkAddFeedback(result, nextSymbols.length, nextSymbols));
        if (result.added > 0 || result.errors.length === 0) {
          setPendingSymbol("");
        }

        if (result.added > 0) {
          await refresh();
        }
      }
    } catch (error) {
      if (!mountedRef.current) {
        return;
      }

      setSubmitFeedback({
        tone: "danger",
        ...buildWatchlistFeedbackDisplay(error, "Failed to add symbol"),
        providerSetupHandoff: buildProviderSetupHandoff("symbol-add-exception")
      });
    } finally {
      if (mountedRef.current) {
        setSubmitting(false);
      }
    }
  }, [api.addSymbol, api.bulkAddSymbols, pendingSymbol, refresh, submitting]);

  const applyStarterPack = useCallback(async (id: string) => {
    const pack = WATCHLIST_STARTER_PACKS.find((candidate) => candidate.id === id);
    if (!pack || submitting) {
      return;
    }

    setPendingRemoveSymbol(null);
    setSubmitting(true);
    setActiveStarterPackId(id);
    setSubmitFeedback(null);
    setPendingSymbol(pack.symbols.join(", "));
    try {
      const result = await api.bulkAddSymbols(pack.symbols);
      if (!mountedRef.current) {
        return;
      }

      setSubmitFeedback(buildStarterPackFeedback(pack.label, result, pack.symbols.length, pack.symbols));
      if (result.added > 0 || result.errors.length === 0) {
        setPendingSymbol("");
      }

      if (result.added > 0) {
        await refresh();
      }
    } catch (error) {
      if (!mountedRef.current) {
        return;
      }

      setSubmitFeedback({
        tone: "danger",
        ...buildWatchlistFeedbackDisplay(error, `Failed to add ${pack.label} starter pack.`),
        providerSetupHandoff: buildProviderSetupHandoff("starter-pack-exception")
      });
    } finally {
      if (mountedRef.current) {
        setActiveStarterPackId(null);
        setSubmitting(false);
      }
    }
  }, [api.bulkAddSymbols, refresh, submitting]);

  const removeSymbol = useCallback(async (symbol: string) => {
    const normalizedSymbol = normalizeSymbol(symbol);
    if (pendingRemoveSymbol !== normalizedSymbol) {
      setPendingRemoveSymbol(normalizedSymbol);
      setSelectedSymbol(normalizedSymbol);
      setSubmitFeedback(null);
      return;
    }

    setPendingRemoveSymbol(null);
    setRemoving((current) => ({ ...current, [symbol]: true }));
    try {
      const result = await api.removeSymbol(symbol);
      if (!result.success) {
        throw new Error(`Could not remove ${symbol}.`);
      }

      await refresh();
    } catch (error) {
      if (!mountedRef.current) {
        return;
      }

      setLoadError(buildWatchlistErrorDisplay(error, `Failed to remove ${symbol}`));
    } finally {
      if (mountedRef.current) {
        setRemoving((current) => {
          const { [symbol]: _removed, ...rest } = current;
          return rest;
        });
      }
    }
  }, [api.removeSymbol, pendingRemoveSymbol, refresh]);

  const subscribedSymbols = useMemo(() => symbols?.map((symbol) => symbol.symbol) ?? [], [symbols]);
  const quotesStream = useQuotesStream(subscribedSymbols);

  const quoteStreamHealthy = quotesStream.healthy && hasQuoteRows(quotesStream.snapshot);

  const applyQuotesSnapshot = useCallback((response: WatchlistQuoteSnapshot | null) => {
    if (!hasQuoteRows(response)) {
      setQuoteError({ summary: "Invalid quote snapshot. Fetch latest prices to retry.", details: [] });
      return;
    }
    if (isOlderSnapshot(response.timestamp, lastSnapshotAt.current)) return;
    lastSnapshotAt.current = response.timestamp;
    const next: Record<string, QuotesSnapshotItem> = {};
    for (const quote of response.quotes) {
      next[quote.symbol.toUpperCase()] = quote;
    }

    setQuotes((current) => {
      const previous: Record<string, number> = {};
      const updated = { ...next };
      for (const [symbol, quote] of Object.entries(current)) {
        if (next[symbol]) updated[symbol] = retainLatestQuote(next[symbol], quote);
        if (quote.bidPrice > 0 && quote.askPrice > 0 && quote.midPrice !== null && quote.midPrice !== undefined) {
          previous[symbol] = quote.midPrice;
        }
      }
      previousMidRef.current = previous;
      return updated;
    });
    const receivedAt = Date.now();
    setQuoteFetchedAt(receivedAt);
    setQuoteClock(receivedAt);
    setQuoteError(null);
  }, []);

  useEffect(() => {
    if (quotesStream.healthy) {
      // An old poll cannot replace a valid frame. Malformed frames leave HTTP recovery available.
      if (quoteStreamHealthy) {
        cancelQuoteRequest();
      }
      applyQuotesSnapshot(quotesStream.snapshot);
    }
  }, [applyQuotesSnapshot, cancelQuoteRequest, quotesStream.healthy, quotesStream.snapshot, quoteStreamHealthy]);

  const fetchQuotes = useCallback(async (currentSymbols: readonly string[], manual = false) => {
    const requestKey = buildQuoteSymbolsKey(currentSymbols);
    if (currentSymbols.length === 0 || currentQuoteSymbolsKeyRef.current !== requestKey) {
      return;
    }

    if (manual) {
      // Explicit recovery must not queue behind a stalled background request.
      quoteAbortRef.current?.abort();
      pendingQuoteSymbolsRef.current = null;
      setQuoteRefreshing(true);
    } else if (quoteAbortRef.current && !quoteAbortRef.current.signal.aborted) {
      pendingQuoteSymbolsRef.current = currentSymbols;
      return;
    }

    const controller = new AbortController();
    quoteAbortRef.current = controller;
    const isCurrent = () => mountedRef.current && quoteAbortRef.current === controller
      && !controller.signal.aborted && currentQuoteSymbolsKeyRef.current === requestKey;
    try {
      const response = await api.getLiveQuotesSnapshot(currentSymbols, { signal: controller.signal, allowDevelopmentFallback: false });
      if (isCurrent()) {
        applyQuotesSnapshot(response);
      }
    } catch (error) {
      if (isCurrent() && !isAbortError(error)) {
        setQuoteError(describeApiError(error, "Failed to load live quotes"));
      }
    } finally {
      if (quoteAbortRef.current === controller) {
        quoteAbortRef.current = null;
        const pending = pendingQuoteSymbolsRef.current;
        pendingQuoteSymbolsRef.current = null;
        if (mountedRef.current && manual) {
          setQuoteRefreshing(false);
        }
        if (mountedRef.current && pending) {
          void fetchQuotes(pending);
        }
      }
    }
  }, [api.getLiveQuotesSnapshot, applyQuotesSnapshot]);

  useEffect(() => {
    if (subscribedSymbols.length === 0 || quoteStreamHealthy) {
      return;
    }

    void fetchQuotes(subscribedSymbols);
    const interval = window.setInterval(() => void fetchQuotes(subscribedSymbols), QUOTE_POLL_INTERVAL_MS);
    return () => window.clearInterval(interval);
  }, [fetchQuotes, quoteStreamHealthy, subscribedSymbols]);

  const refreshQuotes = useCallback(async () => {
    if (!quoteRefreshing) {
      await fetchQuotes(subscribedSymbols, true);
    }
  }, [fetchQuotes, quoteRefreshing, subscribedSymbols]);

  const addValidation = validatePendingSymbol(pendingSymbol);
  const pendingSymbols = parseWatchlistSymbols(pendingSymbol);
  const submitError = submitFeedback?.tone === "danger" ? submitFeedback.message : null;
  // Quiet streams and failed refreshes age existing observations without issuing new reads.
  useVisibleInterval(() => setQuoteClock(Date.now()), Object.keys(quotes).length > 0 ? 1000 : null);
  const allRows = useMemo(
    () => buildWatchlistRows(symbols ?? [], removing, quotes, previousMidRef.current, quoteClock, pendingRemoveSymbol, quoteFetchedAt),
    [pendingRemoveSymbol, quotes, removing, symbols, quoteClock, quoteFetchedAt]
  );
  const rows = useMemo(
    () => sortAndFilterWatchlistRows(allRows, sort, hideStale),
    [allRows, sort, hideStale]
  );
  const toggleSort = useCallback((columnId: WatchlistSortColumn) => {
    setSort((current) => toggleWatchlistSort(current, columnId));
  }, []);

  useEffect(() => {
    if (rows.length === 0) {
      if (selectedSymbol !== null) {
        setSelectedSymbol(null);
      }
      if (pendingRemoveSymbol !== null) {
        setPendingRemoveSymbol(null);
      }
      return;
    }

    if (!selectedSymbol || !rows.some((row) => row.symbol === selectedSymbol)) {
      setSelectedSymbol(rows[0].symbol);
    }

    if (pendingRemoveSymbol && !rows.some((row) => row.symbol === pendingRemoveSymbol)) {
      setPendingRemoveSymbol(null);
    }
  }, [pendingRemoveSymbol, rows, selectedSymbol]);

  const selectSymbol = useCallback((symbol: string) => {
    const normalizedSymbol = normalizeSymbol(symbol);
    setSelectedSymbol(normalizedSymbol);
    if (pendingRemoveSymbol && pendingRemoveSymbol !== normalizedSymbol) {
      setPendingRemoveSymbol(null);
    }
  }, [pendingRemoveSymbol]);

  const selectedRow = rows.find((row) => row.symbol === selectedSymbol) ?? rows[0] ?? null;
  const listState = buildListState(symbols, loadError);
  const totalQuoteCount = allRows.filter((row) => row.hasQuote).length;
  const totalStaleCount = allRows.filter((row) => row.quoteStale).length;
  const oldest = allRows.reduce<WatchlistRowViewModel | null>((previous, row) =>
    row.quoteAgeMs !== null && row.quoteAgeMs > (previous?.quoteAgeMs ?? -1) ? row : previous, null);
  const quoteStatus = buildQuoteStatus({
    listState,
    rowCount: allRows.length,
    quoteCount: totalQuoteCount,
    staleCount: totalStaleCount,
    unknownAgeCount: allRows.filter((row) => row.hasQuote && row.quoteAgeMs === null).length,
    quoteError,
    quoteFetchedAt
  });
  const staleFilterCommand = buildStaleFilterCommand(allRows.length, totalStaleCount, hideStale);
  const addSymbolField = buildWatchlistAddSymbolField(submitFeedback, submitting);

  return {
    pendingSymbol,
    setPendingSymbol,
    refreshing,
    submitting,
    submitError,
    submitFeedback,
    loadError,
    stats: buildWatchlistStats(stats),
    rows,
    sort,
    toggleSort,
    hideStale,
    setHideStale: (value) => {
      setPendingRemoveSymbol(null);
      setHideStale(value);
    },
    staleFilterCommand,
    listRetryCommand: buildListRetryCommand(refreshing),
    listState,
    listDescription: buildListDescription(listState, rows.length, allRows.length, hideStale, loadError),
    tableLabel: "Subscribed symbol watchlist",
    tableCaption: buildTableCaption(sort, hideStale),
    formLabel: "Add symbols to the watchlist",
    addSymbolField,
    inputId: addSymbolField.id,
    inputPlaceholder: addSymbolField.placeholder,
    inputHelpId: addSymbolField.describedBy,
    inputHelpText: addSymbolField.helperText,
    addButtonLabel: submitting ? "Adding…" : pendingSymbols.length > 1 ? `Add ${pendingSymbols.length}` : "Add",
    addButtonAriaLabel: addValidation
      ? `Add symbol unavailable: ${addValidation}`
      : pendingSymbols.length > 1
        ? `Add ${pendingSymbols.length} symbols to watchlist: ${pendingSymbols.join(", ")}`
        : `Add ${pendingSymbols[0]} to watchlist`,
    addDisabled: submitting || addValidation !== null,
    addDisabledReason: submitting ? "Symbol add request is already running." : addValidation,
    toolbarItems: buildToolbarItems(stats, rows.length, listState),
    quoteStatusLabel: quoteStatus.label,
    quoteStatusTone: quoteStatus.tone,
    quoteStatusDetails: quoteStatus.details,
    snapshotReceivedAt: quoteFetchedAt !== null ? new Date(quoteFetchedAt).toISOString() : null,
    oldestQuoteTimestamp: oldest ? quotes[oldest.symbol.toUpperCase()].timestamp : null,
    quoteClock,
    quoteFreshnessError: quoteError?.summary ?? null,
    quoteStreamHealthy,
    quoteProviderSetupHandoff: quoteError ? buildProviderSetupHandoff("live-quotes") : null,
    quoteRefreshCommand: buildQuoteRefreshCommand(listState, allRows.length, quoteRefreshing),
    starterPackGroupLabel: "Watchlist starter packs",
    starterPackEyebrow: "Quick add",
    starterPacks: buildStarterPackCommands(submitting, activeStarterPackId),
    selectedSymbol: selectedRow?.symbol ?? null,
    selectedRowId: selectedRow?.symbol ?? null,
    selectedDetail: buildWatchlistSelectedDetail(selectedRow, quoteError !== null),
    detailPanelId: "watchlist-selected-symbol-detail",
    detailPanelTitle: "Selected symbol inspector",
    detailPanelDescription: "Inspect the active watchlist row without leaving Data.",
    detailPanelEmptyText: "No symbol is selected. Add a symbol or wait for the watchlist to load.",
    detailPanelAriaLabel: "Selected watchlist symbol detail",
    selectSymbol,
    refresh,
    refreshQuotes,
    addPendingSymbol,
    applyStarterPack,
    removeSymbol
  };
}

export function buildWatchlistAddSymbolField(
  submitFeedback: WatchlistSubmitFeedback | null,
  submitting: boolean
): WatchlistAddSymbolFieldViewModel {
  const helperId = "add-symbol-help";
  const feedbackId = "add-symbol-feedback";
  const invalid = submitFeedback?.tone === "danger";

  return {
    id: "add-symbol-input",
    label: "Add symbol",
    placeholder: "Add symbols (e.g. MSFT, SPY)",
    helperId,
    helperText: "Paste one or more symbols separated by spaces or commas. Meridian normalizes them to uppercase.",
    feedbackId,
    feedbackRole: submitFeedback?.tone === "success" ? "status" : "alert",
    describedBy: submitFeedback ? `${feedbackId} ${helperId}` : helperId,
    invalid,
    errorMessageId: invalid ? feedbackId : undefined,
    disabled: submitting
  };
}

export function buildWatchlistRows(
  symbols: SymbolRecord[],
  removing: Record<string, boolean> = {},
  quotes: Record<string, QuotesSnapshotItem> = {},
  previousMid: Record<string, number> = {},
  now = Date.now(),
  pendingRemoveSymbol: string | null = null,
  receivedAt: number | null = now
): WatchlistRowViewModel[] {
  const pendingRemoveKey = pendingRemoveSymbol ? normalizeSymbol(pendingRemoveSymbol) : null;
  return [...symbols]
    .sort((left, right) => left.symbol.localeCompare(right.symbol))
    .map((record) => {
      const isRemoving = removing[record.symbol] === true;
      const removeConfirmationPending = pendingRemoveKey === normalizeSymbol(record.symbol);
      const removeStatusId = (isRemoving || removeConfirmationPending)
        ? `watchlist-remove-${stableSymbolId(record.symbol)}-status`
        : null;
      const lastEventLabel = formatRelative(record.lastEventAt);
      const eventCountLabel = formatCount(record.eventCount);
      const historyLabel = record.hasHistoricalData ? "Available" : "Missing";
      const quote = quotes[record.symbol.toUpperCase()];
      const providerLabel = quoteFeedLabel(quote, record.provider ?? "No provider");
      const hasBid = !!quote && quote.bidPrice > 0;
      const hasAsk = !!quote && quote.askPrice > 0;
      const hasQuote = hasBid || hasAsk;
      const priorMid = previousMid[record.symbol.toUpperCase()];
      // A quote needs an offset-bearing observation time. Never substitute the snapshot or trade time.
      const observedAt = typeof quote?.timestamp === "string" && QUOTE_INSTANT.test(quote.timestamp)
        && isIsoDate(quote.timestamp.slice(0, 10)) ? Date.parse(quote.timestamp) : NaN;
      const quoteAgeMs = hasQuote && receivedAt !== null && observedAt <= receivedAt && observedAt <= now ? now - observedAt : null;
      const quoteStale = quoteAgeMs !== null && quoteAgeMs > QUOTE_STALE_THRESHOLD_MS;
      const quoteAgeLabel = !quote ? WATCHLIST_NO_QUOTE_LABEL : !hasQuote ? EMPTY_MARKET_LABEL : quoteAgeMs === null ? "Age unknown" : formatRelative(quote.timestamp, now);
      const quoteAgeDescription = !quote ? WATCHLIST_NO_QUOTE_LABEL : !hasQuote ? EMPTY_MARKET_LABEL : quoteAgeMs === null ? "Quote age unknown"
        : (quoteStale ? "Stale quote, " : "Quote observed ") + quoteAgeLabel;
      const lastTone = resolveLastTone(quote, priorMid);
      const session = quote?.session ?? null;
      const changeLabel = session ? formatChange(session.change) : WATCHLIST_EMPTY_VALUE;
      const changePercentLabel = session ? formatChangePercent(session.changePercent) : WATCHLIST_EMPTY_VALUE;
      const dayRangeLabel = session ? formatDayRange(session.high, session.low) : WATCHLIST_EMPTY_VALUE;
      const changeTone = resolveChangeTone(session?.change);

      return {
        symbol: record.symbol,
        status: record.status,
        statusVariant: statusVariant(record.status),
        providerLabel,
        lastEventLabel,
        eventCountLabel,
        historyLabel,
        hasHistoricalData: record.hasHistoricalData,
        bidLabel: quote ? formatPriceSize(quote.bidPrice, quote.bidSize) : WATCHLIST_EMPTY_VALUE,
        askLabel: quote ? formatPriceSize(quote.askPrice, quote.askSize) : WATCHLIST_EMPTY_VALUE,
        lastPriceLabel: quote ? formatPrice(quote.lastPrice) : WATCHLIST_EMPTY_VALUE,
        changeLabel,
        changePercentLabel,
        dayRangeLabel,
        spreadLabel: hasBid && hasAsk ? formatSpread(quote.spread, quote.midPrice) : WATCHLIST_EMPTY_VALUE,
        quoteAgeLabel,
        hasQuote,
        quoteStale,
        lastTone,
        changeTone,
        isRemoving,
        quoteHref: workstationRouteWithQuery("dataQuotes", { symbol: record.symbol }),
        quoteAriaLabel: `View live quotes for ${record.symbol}`,
        inspectLabel: "Inspect",
        inspectAriaLabel: `Inspect ${record.symbol} watchlist detail`,
        removeLabel: isRemoving ? "Removing…" : removeConfirmationPending ? "Confirm remove" : "Remove",
        removeButtonVariant: removeConfirmationPending ? "destructive" : "outline",
        removeStatusId,
        removeStatusLabel: isRemoving ? "Removing" : removeConfirmationPending ? "Pending confirmation" : null,
        removeStatusTone: isRemoving ? "danger" : "warning",
        removeAriaLabel: isRemoving
          ? `Removing ${record.symbol} from watchlist`
          : removeConfirmationPending
            ? `Confirm remove ${record.symbol} from watchlist. This stops watchlist tracking for this row.`
            : `Remove ${record.symbol} from watchlist`,
        removeDisabledReason: isRemoving ? `${record.symbol} removal is already running.` : null,
        rowSelectAriaLabel: `Select ${record.symbol} watchlist row. ${record.symbol}. Status ${record.status}. ${quoteAgeDescription}.${removeConfirmationPending ? " Remove confirmation pending." : ""}`,
        ariaLabel: `${record.symbol}. Status ${record.status}. ${quoteAgeDescription}. Bid ${hasBid ? formatPriceSize(quote.bidPrice, quote.bidSize) : "not available"}. Ask ${hasAsk ? formatPriceSize(quote.askPrice, quote.askSize) : "not available"}. Last ${quote ? formatPrice(quote.lastPrice) : "not available"}. Change ${changeLabel}. Change percent ${changePercentLabel}. Day high low ${dayRangeLabel}. Provider ${providerLabel}. Last event ${lastEventLabel}. ${eventCountLabel} events. History ${historyLabel}.${removeConfirmationPending ? " Remove confirmation pending." : ""}`,
        lastPriceValue: toFiniteNumber(quote?.lastPrice),
        changeValue: toFiniteNumber(session?.change),
        changePercentValue: toFiniteNumber(session?.changePercent),
        spreadValue: hasBid && hasAsk ? toFiniteNumber(quote.spread) : null,
        quoteAgeMs
      };
    });
}

export function sortAndFilterWatchlistRows(
  rows: WatchlistRowViewModel[],
  sort: WatchlistSortState,
  hideStale: boolean
): WatchlistRowViewModel[] {
  const filtered = hideStale ? rows.filter((row) => !row.quoteStale) : rows;
  const direction = sort.direction === "asc" ? 1 : -1;
  return [...filtered].sort((left, right) => {
    const leftKey = sortKeyFor(left, sort.columnId);
    const rightKey = sortKeyFor(right, sort.columnId);
    const leftMissing = leftKey === null;
    const rightMissing = rightKey === null;
    if (leftMissing && rightMissing) {
      return left.symbol.localeCompare(right.symbol);
    }
    if (leftMissing) return 1;
    if (rightMissing) return -1;

    const primary = compareSortKeys(leftKey as number | string, rightKey as number | string);
    if (primary !== 0) {
      return primary * direction;
    }
    return left.symbol.localeCompare(right.symbol);
  });
}

function sortKeyFor(row: WatchlistRowViewModel, columnId: WatchlistSortColumn): number | string | null {
  switch (columnId) {
    case "symbol":
      return row.symbol;
    case "status":
      return STATUS_RANK[row.status];
    case "last":
      return row.lastPriceValue;
    case "change-percent":
      return row.changePercentValue;
    case "spread":
      return row.spreadValue;
    case "quote-age":
      return row.quoteAgeMs;
  }
}

function compareSortKeys(left: number | string, right: number | string): number {
  if (typeof left === "string" && typeof right === "string") {
    return left.localeCompare(right);
  }
  if (typeof left === "number" && typeof right === "number") {
    return left - right;
  }
  return String(left).localeCompare(String(right));
}

function toFiniteNumber(value: number | null | undefined): number | null {
  return typeof value === "number" && Number.isFinite(value) ? value : null;
}

export function toggleWatchlistSort(
  current: WatchlistSortState,
  columnId: WatchlistSortColumn,
  defaultSort: WatchlistSortState = DEFAULT_SORT
): WatchlistSortState {
  if (current.columnId !== columnId) {
    return { columnId, direction: columnId === "symbol" ? "asc" : "desc" };
  }
  if (current.direction === "desc") {
    return { columnId, direction: "asc" };
  }
  return defaultSort;
}

export function buildWatchlistSelectedDetail(
  row: WatchlistRowViewModel | null,
  refreshFailed = false
): WatchlistSelectedDetail | null {
  if (!row) {
    return null;
  }

  const description = !row.hasQuote
    ? row.quoteAgeLabel === EMPTY_MARKET_LABEL
      ? "The latest update withdrew both sides. There is no bid, ask or current spread."
      : "No live quote has been returned for this symbol yet. Check provider setup or refresh prices after the subscription settles."
    : row.quoteAgeMs === null
      ? "The quote time cannot be verified. Fetch latest prices before relying on this quote."
      : row.quoteStale
        ? "The latest quote is stale. Fetch latest prices or verify provider connectivity before using this row as current evidence."
        : refreshFailed
          ? "The refresh failed. These prices are from the last available quote."
          : "The quoted prices and observation age are ready for operator review.";

  return {
    symbol: row.symbol,
    title: row.symbol,
    subtitle: `${row.providerLabel} - ${row.eventCountLabel} events - history ${row.historyLabel.toLowerCase()}`,
    description,
    statusLabel: row.status,
    statusVariant: row.statusVariant,
    statusAriaLabel: `${row.symbol} status ${row.status}`,
    regionLabel: `${row.symbol} watchlist detail`,
    quoteActionLabel: "Open live quote",
    quoteActionHref: row.quoteHref,
    quoteActionAriaLabel: row.quoteAriaLabel,
    fields: [
      buildSelectedDetailField("Bid x size", row.bidLabel, row.hasQuote ? "default" : "muted"),
      buildSelectedDetailField("Ask x size", row.askLabel, row.hasQuote ? "default" : "muted"),
      buildSelectedDetailField("Last", row.lastPriceLabel, row.lastTone),
      buildSelectedDetailField("Chg", row.changeLabel, row.changeTone),
      buildSelectedDetailField("Chg%", row.changePercentLabel, row.changeTone),
      buildSelectedDetailField("Day H/L", row.dayRangeLabel, row.hasQuote ? "default" : "muted"),
      buildSelectedDetailField("Spread", row.spreadLabel, row.hasQuote ? "default" : "muted"),
      buildSelectedDetailField("Quote age", row.quoteAgeLabel, !row.hasQuote ? "muted" : refreshFailed || row.quoteStale || row.quoteAgeMs === null ? "warning" : "success"),
      buildSelectedDetailField("Provider", row.providerLabel, row.providerLabel === "No provider" ? "warning" : "default"),
      buildSelectedDetailField("History", row.historyLabel, row.hasHistoricalData ? "success" : "warning"),
      buildSelectedDetailField("Last event", row.lastEventLabel, row.lastEventLabel === "Never" ? "muted" : "default")
    ]
  };
}

function buildSelectedDetailField(
  label: string,
  value: string,
  tone: WatchlistDetailFieldTone
): WatchlistSelectedDetailField {
  return { label, value, tone };
}

export function buildWatchlistStats(stats: SymbolStatistics | null): MetricSnapshot[] {
  return [
    buildStat("total", "Total", stats?.totalSymbols),
    buildStat("monitored", "Monitored", stats?.monitoredSymbols),
    buildStat("archived", "Archived", stats?.archivedSymbols),
    buildStat("errors", "Errors", stats?.symbolsWithErrors, stats && stats.symbolsWithErrors > 0 ? "danger" : "default")
  ];
}

export { formatRelativeAge as formatRelative } from "@/lib/time";

export function validatePendingSymbol(value: string): string | null {
  return parseWatchlistSymbols(value).length === 0 ? "Enter at least one symbol before adding it." : null;
}

export function parseWatchlistSymbols(value: string): string[] {
  const symbols = value
    .split(/[\s,]+/)
    .map((symbol) => normalizeSymbol(symbol))
    .filter(Boolean);

  return Array.from(new Set(symbols));
}

function buildQuoteSymbolsKey(symbols: readonly string[]): string {
  return symbols.map((symbol) => normalizeSymbol(symbol)).sort().join("|");
}

export function buildBulkAddFeedback(
  result: { added: number; skipped: number; errors: string[] },
  requestedCount: number,
  requestedSymbols: readonly string[] = []
): WatchlistSubmitFeedback {
  const base = `Added ${formatCount(result.added)} of ${formatCount(requestedCount)} symbol${requestedCount === 1 ? "" : "s"}`;
  const skipped = result.skipped > 0 ? `; ${formatCount(result.skipped)} skipped` : "";
  const errors = result.errors.length > 0 ? `; ${result.errors.join("; ")}` : "";
  const nextActionHandoff = result.added > 0 ? buildLiveQuoteHandoff(requestedSymbols, "bulk-add") : undefined;

  if (result.errors.length > 0 && result.added === 0) {
    return {
      tone: "danger",
      message: `${base}${skipped}${errors}.`,
      providerSetupHandoff: buildProviderSetupHandoff("bulk-add-errors")
    };
  }

  if (result.errors.length > 0 || result.skipped > 0) {
    return {
      tone: "warning",
      message: `${base}${skipped}${errors}.`,
      ...(result.errors.length > 0 ? { providerSetupHandoff: buildProviderSetupHandoff("bulk-add-partial") } : {}),
      ...(nextActionHandoff ? { nextActionHandoff } : {})
    };
  }

  return {
    tone: "success",
    message: `${base}.`,
    ...(nextActionHandoff ? { nextActionHandoff } : {})
  };
}

export function buildStarterPackFeedback(
  label: string,
  result: { added: number; skipped: number; errors: string[] },
  requestedCount: number,
  requestedSymbols: readonly string[] = []
): WatchlistSubmitFeedback {
  const base = `${label}: added ${formatCount(result.added)} of ${formatCount(requestedCount)} symbols`;
  const skipped = result.skipped > 0 ? `; ${formatCount(result.skipped)} skipped` : "";
  const errors = result.errors.length > 0 ? `; ${result.errors.join("; ")}` : "";
  const nextActionHandoff = result.added > 0 ? buildLiveQuoteHandoff(requestedSymbols, "starter-pack") : undefined;

  if (result.errors.length > 0 && result.added === 0) {
    return {
      tone: "danger",
      message: `${base}${skipped}${errors}.`,
      providerSetupHandoff: buildProviderSetupHandoff("starter-pack-errors")
    };
  }

  if (result.errors.length > 0 || result.skipped > 0) {
    return {
      tone: "warning",
      message: `${base}${skipped}${errors}.`,
      ...(result.errors.length > 0 ? { providerSetupHandoff: buildProviderSetupHandoff("starter-pack-partial") } : {}),
      ...(nextActionHandoff ? { nextActionHandoff } : {})
    };
  }

  return {
    tone: "success",
    message: `${base}.`,
    ...(nextActionHandoff ? { nextActionHandoff } : {})
  };
}

export function buildProviderSetupHandoff(reason: string): WatchlistProviderSetupHandoff {
  return {
    href: WORKSTATION_ROUTE_CATALOG.settingsAlpacaProviderSetup,
    label: "Fix provider setup",
    ariaLabel: `Open provider setup from watchlist ${reason}`,
    detail: "Review provider credentials and connection status in Settings."
  };
}

export function buildLiveQuoteHandoff(symbols: readonly string[], reason: string): WatchlistRouteHandoff | undefined {
  const symbol = symbols.map((candidate) => normalizeSymbol(candidate)).find(Boolean);
  if (!symbol) {
    return undefined;
  }

  return {
    href: workstationRouteWithQuery("dataQuotes", { symbol }),
    label: "Review live quote",
    ariaLabel: `Open live quotes for ${symbol} from watchlist ${reason}`,
    detail: `Review the ${symbol} live quote, chart, and quick-trade ticket.`
  };
}

export function buildStarterPackCommands(
  submitting: boolean,
  activeStarterPackId: string | null
): WatchlistStarterPackCommandState[] {
  return WATCHLIST_STARTER_PACKS.map((pack) => {
    const busy = submitting && activeStarterPackId === pack.id;
    return {
      id: pack.id,
      label: pack.label,
      symbols: pack.symbols,
      symbolsLabel: pack.symbols.join(", "),
      ariaLabel: busy
        ? `Adding ${pack.label} starter pack`
        : `Add ${pack.label} starter pack: ${pack.symbols.join(", ")}`,
      busyLabel: `Adding ${pack.label}…`,
      disabled: submitting,
      disabledReason: submitting ? "Wait for the current symbol add request to finish." : null,
      busy
    };
  });
}

function buildStat(
  id: string,
  label: string,
  value: number | undefined,
  tone: MetricSnapshot["tone"] = "default"
): MetricSnapshot {
  const displayValue = value === undefined ? WATCHLIST_EMPTY_VALUE : formatCount(value);
  return {
    id,
    label,
    value: displayValue,
    delta: "",
    tone
  };
}

export function buildListRetryCommand(refreshing: boolean): WatchlistListRetryCommandState {
  const label = refreshing ? "Retrying…" : "Retry watchlist";

  return {
    label,
    ariaLabel: refreshing ? "Retrying symbol watchlist load" : "Retry symbol watchlist load",
    disabled: refreshing,
    disabledReason: refreshing ? "Watchlist refresh is already running." : null,
    busy: refreshing
  };
}

function buildListState(symbols: SymbolRecord[] | null, loadError: ApiErrorDisplay | null): WatchlistListState {
  if (loadError && symbols === null) {
    return "error";
  }

  if (symbols === null) {
    return "loading";
  }

  if (symbols.length === 0) {
    return "empty";
  }

  return "ready";
}

function buildListDescription(
  state: WatchlistListState,
  visibleCount: number,
  totalCount: number,
  hideStale: boolean,
  loadError: ApiErrorDisplay | null
): string {
  switch (state) {
    case "loading":
      return "Loading symbols…";
    case "error":
      return loadError?.summary ?? "Symbol watchlist failed to load.";
    case "empty":
      return "No symbols configured. Add one above to start collecting live data.";
    case "ready": {
      const hidden = totalCount - visibleCount;
      if (hideStale && hidden > 0) {
        return `${visibleCount} of ${totalCount} symbol${totalCount === 1 ? "" : "s"} shown; ${hidden} stale hidden.`;
      }
      return `${totalCount} symbol${totalCount === 1 ? "" : "s"} configured.`;
    }
  }
}

const SORT_COLUMN_LABELS: Record<WatchlistSortColumn, string> = {
  "symbol": "symbol",
  "status": "status",
  "last": "last price",
  "change-percent": "day change percent",
  "spread": "spread",
  "quote-age": "quote age"
};

function buildTableCaption(sort: WatchlistSortState, hideStale: boolean): string {
  const directionLabel = sort.direction === "asc" ? "ascending" : "descending";
  const sortLabel = SORT_COLUMN_LABELS[sort.columnId];
  const filterLabel = hideStale ? " Stale rows are hidden." : "";
  return `Subscribed symbols sorted by ${sortLabel} ${directionLabel}.${filterLabel} Columns show status, live bid and ask, last price, day change, day high/low, spread, quote age, provider, and actions.`;
}

export function buildStaleFilterCommand(
  rowCount: number,
  staleCount: number,
  hideStale: boolean
): WatchlistFilterCommandState {
  const hiddenCount = hideStale ? staleCount : 0;
  if (rowCount === 0) {
    return {
      label: "Hide stale",
      ariaLabel: "Hide stale quotes. Disabled because there are no symbols yet.",
      pressed: false,
      disabled: true,
      disabledReason: "Add a symbol before filtering stale quotes.",
      hiddenCount: 0
    };
  }

  if (staleCount === 0 && !hideStale) {
    return {
      label: "Hide stale",
      ariaLabel: "Hide stale quotes. No stale quotes detected.",
      pressed: false,
      disabled: true,
      disabledReason: "No stale quotes to hide.",
      hiddenCount: 0
    };
  }

  const label = hideStale ? `Show all (${staleCount} hidden)` : `Hide stale (${staleCount})`;
  return {
    label,
    ariaLabel: hideStale ? `${label}. Stale quotes hidden.` : `${label}. Hide stale quotes.`,
    pressed: hideStale,
    disabled: false,
    disabledReason: null,
    hiddenCount
  };
}

function buildToolbarItems(
  stats: SymbolStatistics | null,
  rowCount: number,
  listState: WatchlistListState
): WatchlistScreenViewModel["toolbarItems"] {
  return [
    { id: "visible", label: "Visible", value: listState === "ready" ? formatCount(rowCount) : WATCHLIST_EMPTY_VALUE },
    { id: "monitored", label: "Monitored", value: stats ? formatCount(stats.monitoredSymbols) : WATCHLIST_EMPTY_VALUE, active: Boolean(stats && stats.monitoredSymbols > 0) },
    { id: "errors", label: "Errors", value: stats ? formatCount(stats.symbolsWithErrors) : WATCHLIST_EMPTY_VALUE, active: Boolean(stats && stats.symbolsWithErrors > 0) },
    { id: "events", label: "24h events", value: stats ? formatCount(stats.totalEventsLast24h) : WATCHLIST_EMPTY_VALUE }
  ];
}

export function buildQuoteStatus({
  listState,
  rowCount,
  quoteCount,
  staleCount,
  quoteError,
  quoteFetchedAt,
  unknownAgeCount
}: {
  listState: WatchlistListState;
  rowCount: number;
  quoteCount: number;
  staleCount: number;
  quoteError: ApiErrorDisplay | null;
  quoteFetchedAt: number | null;
  unknownAgeCount: number;
}): { label: string; tone: WatchlistQuoteStatusTone; details: string[] } {
  if (listState === "empty") {
    return { label: "Live prices are idle until symbols are added.", tone: "default", details: [] };
  }

  if (quoteError) {
    return { label: `Live prices unavailable: ${quoteError.summary}`, tone: "danger", details: quoteError.details };
  }

  if (quoteFetchedAt !== null) {
    const coverageLabel = quoteCount === rowCount
      ? `Quotes for ${rowCount} symbol${rowCount === 1 ? "" : "s"}`
      : `Quotes for ${quoteCount} of ${rowCount} symbols`;
    const parts = [coverageLabel];
    if (staleCount > 0) {
      parts.push(`${staleCount} stale`);
    }
    if (unknownAgeCount > 0) {
      parts.push(`${unknownAgeCount} age unknown`);
    }

    return {
      label: parts.join(" · "),
      tone: quoteCount === rowCount && staleCount === 0 && unknownAgeCount === 0 ? "default" : "warning",
      details: []
    };
  }

  return { label: "Live prices waiting for first tick.", tone: "warning", details: [] };
}

export function buildQuoteRefreshCommand(
  listState: WatchlistListState,
  rowCount: number,
  refreshing: boolean
): WatchlistQuoteRefreshCommandState {
  // Asks the market-data provider for new quotes on demand, so it is named for that work.
  const label = refreshing ? "Fetching prices…" : "Fetch latest prices";

  if (refreshing) {
    return {
      label,
      ariaLabel: label,
      disabled: true,
      disabledReason: "Live prices are already being fetched.",
      busy: true
    };
  }

  if (listState === "loading") {
    return {
      label,
      ariaLabel: label,
      disabled: true,
      disabledReason: "Wait for symbols to load before fetching live prices.",
      busy: false
    };
  }

  if (listState === "error") {
    return {
      label,
      ariaLabel: label,
      disabled: true,
      disabledReason: "Resolve the symbol list error before fetching live prices.",
      busy: false
    };
  }

  if (listState === "empty" || rowCount === 0) {
    return {
      label,
      ariaLabel: label,
      disabled: true,
      disabledReason: "Add a symbol before fetching live prices.",
      busy: false
    };
  }

  return {
    label,
    ariaLabel: label,
    disabled: false,
    disabledReason: null,
    busy: false
  };
}

function buildWatchlistErrorDisplay(error: unknown, fallback: string): ApiErrorDisplay {
  return describeApiError(error, fallback);
}

function buildWatchlistFeedbackDisplay(
  error: unknown,
  fallback: string
): Pick<WatchlistSubmitFeedback, "message" | "details"> {
  const display = describeApiError(error, fallback);
  return {
    message: display.summary,
    details: display.details
  };
}

function statusVariant(status: SymbolRecord["status"]): WatchlistBadgeVariant {
  switch (status) {
    case "Active":
      return "success";
    case "Monitored":
      return "default";
    case "Archived":
      return "outline";
    case "Error":
      return "danger";
  }
}

function normalizeSymbol(value: string): string {
  return value.trim().toUpperCase();
}

function stableSymbolId(value: string): string {
  const stable = normalizeSymbol(value).toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "");
  return stable || "symbol";
}

function formatCount(value: number): string {
  return formatCountValue(value);
}

function formatPrice(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return WATCHLIST_EMPTY_VALUE;
  }

  return formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 4 });
}

function formatSize(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return WATCHLIST_EMPTY_VALUE;
  }

  return formatCountValue(value);
}

function formatPriceSize(price: number | null | undefined, size: number | null | undefined): string {
  if (!price || price <= 0) return WATCHLIST_EMPTY_VALUE;
  return `${formatPrice(price)} x ${formatSize(size)}`;
}

function formatSpread(spread: number | null | undefined, mid: number | null | undefined): string {
  if (spread === null || spread === undefined || Number.isNaN(spread)) {
    return WATCHLIST_EMPTY_VALUE;
  }

  if (mid && mid > 0) {
    const basisPoints = (spread / mid) * 10_000;
    return `${formatDecimal(spread, 2)} (${formatDecimal(basisPoints, 1)} bps)`;
  }

  return formatDecimal(spread, 2);
}

function formatChange(value: number | null | undefined): string {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return WATCHLIST_EMPTY_VALUE;
  }

  const sign = value > 0 ? "+" : "";
  return `${sign}${formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 4 })}`;
}

function formatChangePercent(value: number | null | undefined): string {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return WATCHLIST_EMPTY_VALUE;
  }

  const sign = value > 0 ? "+" : "";
  return `${sign}${formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}%`;
}

function formatDayRange(high: number | null | undefined, low: number | null | undefined): string {
  return `${formatPrice(high)} / ${formatPrice(low)}`;
}

function resolveLastTone(quote: QuotesSnapshotItem | undefined, previousMid: number | undefined): WatchlistPriceTone {
  if (!quote || quote.lastPrice === null || quote.lastPrice === undefined || previousMid === undefined) {
    return "default";
  }

  if (quote.lastPrice > previousMid) {
    return "success";
  }

  if (quote.lastPrice < previousMid) {
    return "danger";
  }

  return "default";
}

function resolveChangeTone(value: number | null | undefined): WatchlistDetailFieldTone {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return "muted";
  }

  if (value > 0) {
    return "success";
  }

  if (value < 0) {
    return "danger";
  }

  return "default";
}
