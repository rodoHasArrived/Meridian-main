import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { ChartEvidence, ChartEvidenceValue } from "@/components/charts/chart-evidence";
import { getHistoricalBars } from "@/lib/api";
import { historicalBarsEndpoint } from "@/lib/workstation-endpoints";
import type { HistoricalBarPoint, HistoricalBarsResponse } from "@/types";
import {
  CANDLESTICK_BOLLINGER_MULTIPLIER,
  CANDLESTICK_BOLLINGER_PERIOD,
  CANDLESTICK_RSI_PERIOD,
  computeBollingerBands,
  computeCandlestickIndicators,
  computeRsi,
  computeSimpleMovingAverage,
  smaSeriesForPeriod,
  type BollingerBand,
  type CandlestickIndicatorSet
} from "@/lib/historical-chart/indicators";
import { createIndicatorsWorker } from "@/lib/historical-chart/indicators-worker-client";
import { useOffThreadCompute } from "@/lib/perf/off-thread-compute";
import { formatFixed, formatDecimal } from "@/lib/format";
import { formatMarketPrice, formatMarketSize } from "@/lib/quote-publication";
import { sumAmounts } from "@/lib/exact-decimal";

// Re-exported for backward compatibility with existing importers/tests.
export {
  computeBollingerBands,
  computeRsi,
  computeSimpleMovingAverage,
  type BollingerBand
} from "@/lib/historical-chart/indicators";

export type ChartMode = "line" | "candles";

export interface HistoricalChartTimeframe {
  readonly id: string;
  readonly label: string;
  readonly intervalMinutes: number;
  readonly lookbackDays: number;
}

export const HISTORICAL_CHART_TIMEFRAMES: readonly HistoricalChartTimeframe[] = [
  { id: "1D", label: "1D", intervalMinutes: 5, lookbackDays: 1 },
  { id: "5D", label: "5D", intervalMinutes: 15, lookbackDays: 5 },
  { id: "1M", label: "1M", intervalMinutes: 60, lookbackDays: 30 },
  { id: "3M", label: "3M", intervalMinutes: 240, lookbackDays: 90 },
  { id: "1Y", label: "1Y", intervalMinutes: 1440, lookbackDays: 365 }
];

type FetchStatus = "idle" | "loading" | "ready" | "error" | "incomplete";

function historicalQueryFailure(response: HistoricalBarsResponse): string | null {
  if (response.success && !response.isPartial && !response.fileFailures?.length) return null;
  const failures = response.fileFailures ?? [];
  const detail = failures.length > 0
    ? ` Failed sources: ${failures.map((failure) => failure.sourceFile).join(", ")}.`
    : "";
  return `${response.message ?? "Historical query incomplete. Repair the stored data and retry."}${detail}`;
}

interface FetchState {
  status: FetchStatus;
  bars: HistoricalBarPoint[];
  errorMessage: string | null;
  appliedTimeframeId: string | null;
}

const initialFetchState: FetchState = {
  status: "idle",
  bars: [],
  errorMessage: null,
  appliedTimeframeId: null
};

export interface HistoricalChartStats {
  open: number | null;
  high: number | null;
  low: number | null;
  last: number | null;
  vwap: number | null;
  volume: number;
  change: number | null;
  changePct: number | null;
}

export interface HistoricalChartTimeframeOption {
  id: string;
  label: string;
  selected: boolean;
  buttonVariant: "default" | "outline";
  ariaPressed: boolean;
  ariaLabel: string;
  testId: string;
  select: () => void;
}

export interface HistoricalChartStatePanel {
  kind: "loading" | "error" | "empty" | "idle";
  role: "status" | "alert";
  ariaLive: "polite" | "assertive";
  title: string;
  detail: string;
  retryLabel: string | null;
  retryAriaLabel: string | null;
  retryBusy: boolean;
  retryDisabled: boolean;
}

export interface HistoricalChartSparklineViewModel {
  width: number;
  height: number;
  viewBox: string;
  ariaLabel: string;
  highGuideY: number;
  lowGuideY: number;
  guideX1: number;
  guideX2: number;
  areaPath: string;
  points: string;
  lastPoint: { x: number; y: number };
  highLabel: { value: string; x: number; y: number };
  lowLabel: { value: string; x: number; y: number };
  stroke: string;
  observations: HistoricalChartMark[];
}

export interface HistoricalChartMark extends ChartEvidence {
  x: number;
  y: number;
}

export interface HistoricalChartStatTile {
  id: string;
  label: string;
  value: string;
}

export interface CandlestickBarViewModel {
  midX: number;
  bodyX: number;
  bodyY: number;
  bodyHeight: number;
  bodyWidth: number;
  wickY1: number;
  wickY2: number;
  isBullish: boolean;
  isDoji: boolean;
  evidence: ChartEvidence;
}

export interface CandlestickSmaOverlay {
  period: number;
  label: string;
  ariaLabel: string;
  stroke: string;
  points: string;
  values: (number | null)[];
}

export interface CandlestickBollingerOverlay {
  period: number;
  multiplier: number;
  label: string;
  ariaLabel: string;
  stroke: string;
  upperPoints: string;
  lowerPoints: string;
  middlePoints: string;
  bandPath: string;
}

export interface CandlestickRsiPanel {
  period: number;
  label: string;
  ariaLabel: string;
  areaTop: number;
  areaHeight: number;
  points: string;
  overboughtY: number;
  oversoldY: number;
  midlineY: number;
  guideX1: number;
  guideX2: number;
  overboughtLabel: { value: string; x: number; y: number };
  oversoldLabel: { value: string; x: number; y: number };
  lastValue: number | null;
  lastValueLabel: string;
  lastValueTone: "overbought" | "oversold" | "neutral";
  lastValueY: number | null;
  values: (number | null)[];
}

export interface CandlestickChartGeometry {
  width: number;
  height: number;
  padX: number;
  slotWidth: number;
  priceAreaHeight: number;
}

export interface CandlestickIndicatorVisibility {
  sma: boolean;
  bollinger: boolean;
  rsi: boolean;
}

export interface CandlestickChartViewModel {
  viewBox: string;
  ariaLabel: string;
  bars: CandlestickBarViewModel[];
  highGuideY: number;
  lowGuideY: number;
  guideX1: number;
  guideX2: number;
  highLabel: { value: string; x: number; y: number };
  lowLabel: { value: string; x: number; y: number };
  volumeBars: { x: number; y: number; width: number; height: number; isBullish: boolean }[];
  priceAreaHeight: number;
  volumeAreaTop: number;
  geometry: CandlestickChartGeometry;
  smaOverlays: CandlestickSmaOverlay[];
  bollingerOverlay: CandlestickBollingerOverlay | null;
  rsiPanel: CandlestickRsiPanel | null;
  references: HistoricalChartMark[];
}

export interface ChartModeOption {
  mode: ChartMode;
  label: string;
  ariaLabel: string;
  ariaPressed: boolean;
  buttonVariant: "default" | "outline";
  select: () => void;
}

export type IndicatorId = "sma" | "bollinger" | "rsi";

export interface IndicatorToggleOption {
  id: IndicatorId;
  label: string;
  ariaLabel: string;
  ariaPressed: boolean;
  buttonVariant: "default" | "outline";
  toggle: () => void;
}

export const COMPARE_SYMBOL_LIMIT = 3;

export const COMPARE_SERIES_COLORS: ReadonlyArray<string> = [
  "var(--chart-compare-1, #7890A4)",
  "var(--chart-compare-2, #8C918F)",
  "var(--chart-compare-3, #29323A)"
];

export type CompareSeriesStatus = "loading" | "ready" | "error" | "empty";

export interface CompareSeriesViewModel {
  symbol: string;
  color: string;
  isBase: boolean;
  status: CompareSeriesStatus;
  points: string;
  lastChangePct: number | null;
  lastChangeLabel: string;
  lastChangeTone: "positive" | "negative" | "neutral";
  ariaLabel: string;
  observations: HistoricalChartMark[];
}

export interface CompareChartViewModel {
  viewBox: string;
  ariaLabel: string;
  width: number;
  height: number;
  padX: number;
  guideX1: number;
  guideX2: number;
  zeroLineY: number;
  highLabel: { value: string; x: number; y: number };
  lowLabel: { value: string; x: number; y: number };
  series: CompareSeriesViewModel[];
}

export interface CompareChipViewModel {
  symbol: string;
  color: string;
  status: CompareSeriesStatus;
  ariaLabel: string;
  removeAriaLabel: string;
  statusLabel: string;
  remove: () => void;
}

export interface HistoricalChartViewModel {
  eyebrow: string;
  title: string;
  description: string;
  activeTimeframeLabel: string;
  timeframeOptions: HistoricalChartTimeframeOption[];
  chartModeOptions: ChartModeOption[];
  activeChartMode: ChartMode;
  indicatorOptions: IndicatorToggleOption[];
  indicators: CandlestickIndicatorVisibility;
  lastPriceText: string;
  changeText: string;
  changeToneClass: string;
  statePanel: HistoricalChartStatePanel | null;
  chart: HistoricalChartSparklineViewModel | null;
  candlestickChart: CandlestickChartViewModel | null;
  compareChart: CompareChartViewModel | null;
  compareActive: boolean;
  compareInput: string;
  setCompareInput: (value: string) => void;
  submitCompareSymbol: (event?: { preventDefault?: () => void }) => void;
  addCompareSymbol: (symbol: string) => boolean;
  removeCompareSymbol: (symbol: string) => void;
  clearCompareSymbols: () => void;
  compareInputId: string;
  compareInputLabel: string;
  compareInputPlaceholder: string;
  compareInputDescribedBy: string;
  compareInputInvalid: boolean;
  compareFeedbackId: string;
  compareFeedbackMessage: string;
  compareFeedbackRole: "alert" | undefined;
  compareFeedbackAriaLive: "assertive" | undefined;
  compareSubmitDisabled: boolean;
  compareSubmitDisabledReason: string | null;
  compareSubmitAriaLabel: string;
  compareFormLabel: string;
  compareChipsListLabel: string;
  compareClearAriaLabel: string;
  compareChips: CompareChipViewModel[];
  compareErrorMessage: string | null;
  compareFailureMessages: string[];
  statTiles: HistoricalChartStatTile[];
  retry: () => void;
}

const DEFAULT_INDICATOR_VISIBILITY: CandlestickIndicatorVisibility = {
  sma: true,
  bollinger: false,
  rsi: false
};

interface CompareSeriesState {
  status: CompareSeriesStatus;
  bars: HistoricalBarPoint[];
  errorMessage: string | null;
  appliedTimeframeId: string | null;
}

const initialCompareSeriesState: CompareSeriesState = {
  status: "loading",
  bars: [],
  errorMessage: null,
  appliedTimeframeId: null
};

export function useHistoricalChartViewModel(symbol: string): HistoricalChartViewModel {
  const [activeTimeframe, setActiveTimeframe] = useState<HistoricalChartTimeframe>(
    HISTORICAL_CHART_TIMEFRAMES[0]!
  );
  const [state, setState] = useState<FetchState>(initialFetchState);
  const [chartMode, setChartMode] = useState<ChartMode>("candles");
  const [indicators, setIndicators] = useState<CandlestickIndicatorVisibility>(DEFAULT_INDICATOR_VISIBILITY);
  const [compareSymbols, setCompareSymbols] = useState<string[]>([]);
  const [compareStates, setCompareStates] = useState<Record<string, CompareSeriesState>>({});
  const [compareInput, setCompareInput] = useState("");
  const [compareErrorMessage, setCompareErrorMessage] = useState<string | null>(null);
  const requestRevision = useRef(0);
  const mounted = useRef(false);
  const requestAbortRef = useRef<AbortController | null>(null);
  const compareRevision = useRef(0);
  const compareAbortsRef = useRef<Map<string, AbortController>>(new Map());

  const fetchBars = useCallback(async (sym: string, tf: HistoricalChartTimeframe) => {
    const revision = requestRevision.current + 1;
    requestRevision.current = revision;
    requestAbortRef.current?.abort();

    if (!sym) {
      requestAbortRef.current = null;
      setState(initialFetchState);
      return;
    }

    const controller = new AbortController();
    requestAbortRef.current = controller;
    setState((prev) => ({ ...prev, status: "loading", errorMessage: null }));

    const today = new Date();
    const fromDate = new Date(today);
    fromDate.setDate(fromDate.getDate() - tf.lookbackDays);

    try {
      const response = await getHistoricalBars(sym, {
        intervalMinutes: tf.intervalMinutes,
        from: formatDateForRequest(fromDate),
        to: formatDateForRequest(today),
        maxBars: 1500
      }, { signal: controller.signal });

      if (!mounted.current || requestRevision.current !== revision) {
        return;
      }

      const failure = historicalQueryFailure(response);
      setState({
        status: failure ? "incomplete" : "ready",
        bars: failure ? [] : response.bars ?? [],
        errorMessage: failure,
        appliedTimeframeId: tf.id
      });
    } catch (err) {
      if (!mounted.current || requestRevision.current !== revision) {
        return;
      }

      setState({
        status: "error",
        bars: [],
        errorMessage: (err as Error)?.message ?? "Failed to load historical bars",
        appliedTimeframeId: tf.id
      });
    } finally {
      if (mounted.current && requestRevision.current === revision && requestAbortRef.current === controller) {
        requestAbortRef.current = null;
      }
    }
  }, []);

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      requestRevision.current += 1;
      requestAbortRef.current?.abort();
      compareRevision.current += 1;
      for (const controller of compareAbortsRef.current.values()) {
        controller.abort();
      }
      compareAbortsRef.current.clear();
    };
  }, []);

  useEffect(() => {
    void fetchBars(symbol, activeTimeframe);
  }, [symbol, activeTimeframe, fetchBars]);

  const fetchCompareSymbol = useCallback(
    async (sym: string, tf: HistoricalChartTimeframe, revision: number) => {
      const existing = compareAbortsRef.current.get(sym);
      existing?.abort();
      const controller = new AbortController();
      compareAbortsRef.current.set(sym, controller);

      const today = new Date();
      const fromDate = new Date(today);
      fromDate.setDate(fromDate.getDate() - tf.lookbackDays);

      try {
        const response = await getHistoricalBars(sym, {
          intervalMinutes: tf.intervalMinutes,
          from: formatDateForRequest(fromDate),
          to: formatDateForRequest(today),
          maxBars: 1500
        }, { signal: controller.signal });

        if (!mounted.current || compareRevision.current !== revision) return;
        const failure = historicalQueryFailure(response);
        if (failure) throw new Error(failure);
        const bars = response.bars ?? [];
        setCompareStates((prev) => ({
          ...prev,
          [sym]: {
            status: bars.length === 0 ? "empty" : "ready",
            bars,
            errorMessage: null,
            appliedTimeframeId: tf.id
          }
        }));
      } catch (err) {
        if (!mounted.current || compareRevision.current !== revision) return;
        if ((err as { name?: string })?.name === "AbortError") return;
        setCompareStates((prev) => ({
          ...prev,
          [sym]: {
            status: "error",
            bars: [],
            errorMessage: (err as Error)?.message ?? "Failed to load compare bars",
            appliedTimeframeId: tf.id
          }
        }));
      } finally {
        if (mounted.current && compareAbortsRef.current.get(sym) === controller) {
          compareAbortsRef.current.delete(sym);
        }
      }
    },
    []
  );

  useEffect(() => {
    const revision = compareRevision.current + 1;
    compareRevision.current = revision;

    // Drop states for removed symbols
    setCompareStates((prev) => {
      const next: Record<string, CompareSeriesState> = {};
      for (const sym of compareSymbols) {
        next[sym] = prev[sym] ?? { ...initialCompareSeriesState };
      }
      return next;
    });

    // Abort fetches for symbols that are no longer in the list
    for (const [sym, controller] of compareAbortsRef.current.entries()) {
      if (!compareSymbols.includes(sym)) {
        controller.abort();
        compareAbortsRef.current.delete(sym);
      }
    }

    for (const sym of compareSymbols) {
      void fetchCompareSymbol(sym, activeTimeframe, revision);
    }
  }, [compareSymbols, activeTimeframe, fetchCompareSymbol]);

  const addCompareSymbol = useCallback(
    (rawSymbol: string): boolean => {
      const normalized = rawSymbol.trim().toUpperCase();
      if (!normalized) {
        setCompareErrorMessage("Enter a symbol to add to the comparison.");
        return false;
      }
      if (normalized === symbol.toUpperCase()) {
        setCompareErrorMessage(`${normalized} is already the base symbol.`);
        return false;
      }
      let added = false;
      setCompareSymbols((prev) => {
        if (prev.includes(normalized)) {
          setCompareErrorMessage(`${normalized} is already in the comparison.`);
          return prev;
        }
        if (prev.length >= COMPARE_SYMBOL_LIMIT) {
          setCompareErrorMessage(`Comparison is limited to ${COMPARE_SYMBOL_LIMIT} symbols.`);
          return prev;
        }
        added = true;
        return [...prev, normalized];
      });
      if (added) {
        setCompareErrorMessage(null);
        setCompareInput("");
      }
      return added;
    },
    [symbol]
  );

  const removeCompareSymbol = useCallback((target: string) => {
    setCompareSymbols((prev) => prev.filter((s) => s !== target));
    setCompareErrorMessage(null);
  }, []);

  const clearCompareSymbols = useCallback(() => {
    setCompareSymbols([]);
    setCompareErrorMessage(null);
  }, []);

  const submitCompareSymbol = useCallback(
    (event?: { preventDefault?: () => void }) => {
      event?.preventDefault?.();
      addCompareSymbol(compareInput);
    },
    [addCompareSymbol, compareInput]
  );

  const stats = useMemo(() => computeChartStats(state.bars), [state.bars]);
  const retry = useCallback(() => {
    void fetchBars(symbol, activeTimeframe);
  }, [activeTimeframe, fetchBars, symbol]);

  const timeframeOptions = useMemo(
    () => HISTORICAL_CHART_TIMEFRAMES.map((timeframe) => ({
      id: timeframe.id,
      label: timeframe.label,
      selected: timeframe.id === activeTimeframe.id,
      buttonVariant: timeframe.id === activeTimeframe.id ? "default" as const : "outline" as const,
      ariaPressed: timeframe.id === activeTimeframe.id,
      ariaLabel: `Show ${timeframe.label} historical bars for ${symbol || "selected symbol"}`,
      testId: `historical-chart-timeframe-${timeframe.id}`,
      select: () => setActiveTimeframe(timeframe)
    })),
    [activeTimeframe.id, symbol]
  );

  const chartModeOptions = useMemo<ChartModeOption[]>(() => [
    {
      mode: "candles",
      label: "Candles",
      ariaLabel: `Switch to candlestick chart for ${symbol || "selected symbol"}`,
      ariaPressed: chartMode === "candles",
      buttonVariant: chartMode === "candles" ? "default" : "outline",
      select: () => setChartMode("candles")
    },
    {
      mode: "line",
      label: "Line",
      ariaLabel: `Switch to line chart for ${symbol || "selected symbol"}`,
      ariaPressed: chartMode === "line",
      buttonVariant: chartMode === "line" ? "default" : "outline",
      select: () => setChartMode("line")
    }
  ], [chartMode, symbol]);

  const toggleIndicator = useCallback((id: IndicatorId) => {
    setIndicators((prev) => ({ ...prev, [id]: !prev[id] }));
  }, []);

  const indicatorOptions = useMemo<IndicatorToggleOption[]>(() => [
    {
      id: "sma",
      label: "SMA",
      ariaLabel: `Toggle simple moving average overlays for ${symbol || "selected symbol"}`,
      ariaPressed: indicators.sma,
      buttonVariant: indicators.sma ? "default" : "outline",
      toggle: () => toggleIndicator("sma")
    },
    {
      id: "bollinger",
      label: "Bollinger",
      ariaLabel: `Toggle Bollinger Bands overlay for ${symbol || "selected symbol"}`,
      ariaPressed: indicators.bollinger,
      buttonVariant: indicators.bollinger ? "default" : "outline",
      toggle: () => toggleIndicator("bollinger")
    },
    {
      id: "rsi",
      label: "RSI",
      ariaLabel: `Toggle RSI sub-panel for ${symbol || "selected symbol"}`,
      ariaPressed: indicators.rsi,
      buttonVariant: indicators.rsi ? "default" : "outline",
      toggle: () => toggleIndicator("rsi")
    }
  ], [indicators.sma, indicators.bollinger, indicators.rsi, symbol, toggleIndicator]);

  const statePanel = buildHistoricalChartStatePanel({
    status: state.status === "ready" && state.appliedTimeframeId !== activeTimeframe.id ? "loading" : state.status,
    bars: state.bars,
    symbol,
    activeTimeframe,
    errorMessage: state.errorMessage
  });

  const compareActive = compareSymbols.length > 0;

  const compareChart = useMemo(() => compareActive
    ? buildCompareChartViewModel({
        baseSymbol: symbol,
        baseBars: state.bars,
        compareSymbols,
        compareStates: Object.fromEntries(Object.entries(compareStates).filter(([, entry]) => entry.appliedTimeframeId === activeTimeframe.id)),
        timeframe: activeTimeframe.label
      })
    : null, [compareActive, symbol, state.bars, compareSymbols, compareStates, activeTimeframe.id, activeTimeframe.label]);

  const compareChips = useMemo<CompareChipViewModel[]>(
    () =>
      compareSymbols.map((sym, idx) => {
        const seriesState = compareStates[sym];
        const status: CompareSeriesStatus = seriesState?.status ?? "loading";
        const statusLabel =
          status === "loading"
            ? "Loading"
            : status === "error"
              ? "Error"
              : status === "empty"
                ? "No bars"
                : "Ready";
        return {
          symbol: sym,
          color: COMPARE_SERIES_COLORS[idx % COMPARE_SERIES_COLORS.length]!,
          status,
          ariaLabel: `Compare symbol ${sym} (${statusLabel.toLowerCase()})`,
          removeAriaLabel: `Remove ${sym} from the comparison`,
          statusLabel,
          remove: () => removeCompareSymbol(sym)
        };
      }),
    [compareSymbols, compareStates, removeCompareSymbol]
  );

  const trimmedCompareInput = compareInput.trim().toUpperCase();
  const compareSubmitDisabledReason = !trimmedCompareInput
    ? "Enter a symbol"
    : compareSymbols.length >= COMPARE_SYMBOL_LIMIT
      ? `Limited to ${COMPARE_SYMBOL_LIMIT} symbols`
      : null;
  const compareFeedbackId = "historical-chart-compare-feedback";
  const compareInputInvalid = compareErrorMessage !== null;
  const compareFeedbackMessage = compareErrorMessage
    ?? `${compareSymbols.length} of ${COMPARE_SYMBOL_LIMIT} comparison symbols active.`;

  // Chronological close prices, computed once per bar set. The heavy SMA/Bollinger/RSI
  // pipeline runs off the main thread (with a synchronous fallback) so toggling
  // indicators or typing a compare symbol no longer recomputes it on the UI thread.
  const chronologicalCloses = useMemo(() => toChronologicalCloses(state.bars), [state.bars]);
  const currentIndicatorKey = candlestickIndicatorKey(chronologicalCloses);
  const { value: candlestickIndicators, valueKey: candlestickIndicatorsKey } = useOffThreadCompute<number[], CandlestickIndicatorSet>({
    input: chronologicalCloses,
    keyOf: () => currentIndicatorKey,
    computeSync: computeCandlestickIndicators,
    createWorker: createIndicatorsWorker
  });
  const currentCandlestickIndicators = candlestickIndicatorsKey === currentIndicatorKey
    ? candlestickIndicators
    : undefined;

  const sparklineChart = useMemo(
    () => buildHistoricalChartSparklineViewModel({ bars: state.bars, stats, symbol, timeframe: activeTimeframe.label }),
    [state.bars, stats, symbol, activeTimeframe.label]
  );
  const candlestickChart = useMemo(
    () =>
      buildCandlestickChartViewModel({
        bars: state.bars,
        stats,
        symbol,
        timeframe: activeTimeframe.label,
        indicators,
        precomputedIndicators: currentCandlestickIndicators
      }),
    [state.bars, stats, symbol, activeTimeframe.label, indicators, currentCandlestickIndicators]
  );

  return {
    eyebrow: "Historical price",
    title: `${symbol || "Symbol"} · ${activeTimeframe.label}`,
    description: `Each ${formatIntervalLabel(activeTimeframe.intervalMinutes)} bar uses all effective stored trades. Provider bars may exclude some trades from prices and VWAP.`,
    activeTimeframeLabel: activeTimeframe.label,
    timeframeOptions,
    chartModeOptions,
    activeChartMode: chartMode,
    indicatorOptions,
    indicators,
    lastPriceText: formatPrice(stats.last, symbol),
    changeText: `${formatChange(stats.change, symbol)} (${formatChangePct(stats.changePct)})`,
    changeToneClass: chartChangeToneClass(stats.change),
    statePanel,
    chart: sparklineChart,
    candlestickChart,
    compareChart,
    compareActive,
    compareFailureMessages: compareSymbols.flatMap((sym) => {
      const failure = compareStates[sym];
      return failure?.status === "error" ? [`${sym}: ${failure.errorMessage ?? "Historical bars unavailable."}`] : [];
    }),
    compareInput,
    setCompareInput,
    submitCompareSymbol,
    addCompareSymbol,
    removeCompareSymbol,
    clearCompareSymbols,
    compareInputId: "historical-chart-compare-input",
    compareInputLabel: "Add a symbol to overlay on the chart",
    compareInputPlaceholder: "Compare with…",
    compareInputDescribedBy: compareFeedbackId,
    compareInputInvalid,
    compareFeedbackId,
    compareFeedbackMessage,
    compareFeedbackRole: compareInputInvalid ? "alert" : undefined,
    compareFeedbackAriaLive: compareInputInvalid ? "assertive" : undefined,
    compareSubmitDisabled: compareSubmitDisabledReason !== null,
    compareSubmitDisabledReason,
    compareSubmitAriaLabel: trimmedCompareInput
      ? `Compare ${trimmedCompareInput} against ${symbol || "selected symbol"}`
      : "Compare another symbol",
    compareFormLabel: `Compare additional symbols against ${symbol || "selected symbol"}`,
    compareChipsListLabel: `Active comparison symbols for ${symbol || "selected symbol"}`,
    compareClearAriaLabel: `Clear all comparison symbols for ${symbol || "selected symbol"}`,
    compareChips,
    compareErrorMessage,
    statTiles: [
      { id: "open", label: "Open", value: formatPrice(stats.open, symbol) },
      { id: "high", label: "High", value: formatPrice(stats.high, symbol) },
      { id: "low", label: "Low", value: formatPrice(stats.low, symbol) },
      { id: "vwap", label: "VWAP", value: formatPrice(stats.vwap, symbol) },
      { id: "volume", label: "Volume", value: formatVolume(stats.volume) }
    ],
    retry
  };
}

export function buildCandlestickChartViewModel({
  bars,
  stats,
  symbol,
  timeframe,
  indicators,
  precomputedIndicators
}: {
  bars: readonly HistoricalBarPoint[];
  stats: HistoricalChartStats;
  symbol: string;
  timeframe: string;
  indicators?: CandlestickIndicatorVisibility;
  /**
   * Optional precomputed indicator arrays (e.g. produced off the main thread).
   * When omitted, the indicators are computed synchronously here as before.
   */
  precomputedIndicators?: CandlestickIndicatorSet;
}): CandlestickChartViewModel | null {
  const visibility: CandlestickIndicatorVisibility = indicators ?? {
    sma: true,
    bollinger: false,
    rsi: false
  };
  const width = 900;
  const priceAreaHeight = 175;
  const volumeGap = 8;
  const volumeAreaHeight = 35;
  const rsiGap = visibility.rsi ? 10 : 0;
  const rsiAreaHeight = visibility.rsi ? 60 : 0;
  const totalHeight = priceAreaHeight + volumeGap + volumeAreaHeight + rsiGap + rsiAreaHeight;
  const padX = 12;
  const padY = 14;
  const volumeAreaTop = priceAreaHeight + volumeGap;
  const rsiAreaTop = volumeAreaTop + volumeAreaHeight + rsiGap;

  if (bars.length === 0 || stats.high === null || stats.low === null) {
    return null;
  }

  const chartBars = toChronologicalChartBars(bars);
  if (chartBars.length === 0) return null;

  const n = chartBars.length;
  const slotWidth = (width - padX * 2) / n;
  const bodyWidth = Math.max(1.5, slotWidth * 0.65);

  const closes = chartBars.map(({ bar }) => bar.close);
  // Ignore malformed or stale worker output. It must be indexed one-for-one with
  // the current bars; otherwise calculate indicators for this render synchronously.
  const compatiblePrecomputedIndicators = hasIndicatorSeriesLength(precomputedIndicators, closes.length)
    ? precomputedIndicators
    : undefined;

  const bollingerBands = visibility.bollinger
    ? compatiblePrecomputedIndicators?.bollinger ?? computeBollingerBands(closes, CANDLESTICK_BOLLINGER_PERIOD, CANDLESTICK_BOLLINGER_MULTIPLIER)
    : null;

  const bollingerExtremes = bollingerBands
    ? bollingerBands.reduce(
        (acc, band) => {
          if (band === null) return acc;
          return {
            min: Math.min(acc.min, band.lower),
            max: Math.max(acc.max, band.upper)
          };
        },
        { min: Infinity, max: -Infinity }
      )
    : { min: Infinity, max: -Infinity };

  const lowerBound = Number.isFinite(bollingerExtremes.min)
    ? Math.min(stats.low, bollingerExtremes.min)
    : stats.low;
  const upperBound = Number.isFinite(bollingerExtremes.max)
    ? Math.max(stats.high, bollingerExtremes.max)
    : stats.high;
  const priceSpan = symbol.includes("/")
    ? Math.max(upperBound - lowerBound, upperBound * 0.000001, Number.MIN_VALUE)
    : Math.max(upperBound - lowerBound, upperBound * 0.001, 0.01);
  const plotH = priceAreaHeight - padY * 2;
  const yForPrice = (price: number): number =>
    padY + (1 - (price - lowerBound) / priceSpan) * plotH;

  const maxVolume = chartBars.reduce((m, { bar }) => Math.max(m, bar.volume), 0);

  const candleBars: CandlestickBarViewModel[] = chartBars.map(({ bar }, i) => {
    const midX = padX + (i + 0.5) * slotWidth;
    const openY = yForPrice(bar.open);
    const closeY = yForPrice(bar.close);
    const highY = yForPrice(bar.high);
    const lowY = yForPrice(bar.low);
    const isBullish = bar.close >= bar.open;
    const isDoji = Math.abs(bar.close - bar.open) < priceSpan * 0.002;
    const bodyTop = Math.min(openY, closeY);
    const bodyH = Math.max(1.5, Math.abs(closeY - openY));
    const prevClose = i > 0 ? chartBars[i - 1]!.bar.close : null;
    const changeFromPrev = prevClose !== null ? bar.close - prevClose : null;
    const changeFromPrevPct = prevClose !== null && prevClose !== 0
      ? (changeFromPrev! / prevClose) * 100
      : null;
    const evidence = historicalBarEvidence(symbol, timeframe, bar, i, [
      barPrice("Open", bar.open, "First stored trade price in the bar."),
      barPrice("High", bar.high, "Highest stored trade price in the bar."),
      barPrice("Low", bar.low, "Lowest stored trade price in the bar."),
      barPrice("Close", bar.close, "Last stored trade price in the bar."),
      { series: "Volume", value: bar.volume, unit: "Instrument units", basis: "Total stored trade size in the bar." }
    ]);
    if (changeFromPrev !== null) {
      evidence.sourceDetail += ` Close change from the previous bar ${formatChangeWithPct(changeFromPrev, changeFromPrevPct)}.`;
    }

    return {
      midX,
      bodyX: midX - bodyWidth / 2,
      bodyY: bodyTop,
      bodyHeight: bodyH,
      bodyWidth,
      wickY1: highY,
      wickY2: lowY,
      isBullish,
      isDoji,
      evidence
    };
  });

  const volumeBars = chartBars.map(({ bar }, i) => {
    const midX = padX + (i + 0.5) * slotWidth;
    const ratio = maxVolume > 0 ? bar.volume / maxVolume : 0;
    const barH = Math.max(1, ratio * volumeAreaHeight);
    return {
      x: midX - bodyWidth / 2,
      y: volumeAreaTop + volumeAreaHeight - barH,
      width: bodyWidth,
      height: barH,
      isBullish: bar.close >= bar.open
    };
  });

  const midXs = candleBars.map((b) => b.midX);

  const smaOverlays = visibility.sma
    ? buildSmaOverlays({ closes, midXs, yForPrice, precomputed: compatiblePrecomputedIndicators })
    : [];

  const bollingerOverlay = visibility.bollinger
    ? buildBollingerOverlay({ closes, midXs, yForPrice, precomputedBands: bollingerBands })
    : null;

  const rsiPanel = visibility.rsi
    ? buildRsiPanel({
        closes,
        midXs,
        areaTop: rsiAreaTop,
        areaHeight: rsiAreaHeight,
        padX,
        width,
        precomputedRsi: compatiblePrecomputedIndicators?.rsi
      })
    : null;

  candleBars.forEach(({ evidence }, index) => {
    const indicators: ChartEvidenceValue[] = [];
    for (const sma of smaOverlays) {
      const value = sma.values[index];
      if (value != null) indicators.push(barPrice(sma.label, value, `Mean of the last ${sma.period} bar closes.`));
    }
    const band = bollingerBands?.[index];
    if (band && bollingerOverlay) {
      const { period, multiplier } = bollingerOverlay;
      indicators.push(
        barPrice("Bollinger upper", band.upper, `${period}-bar close mean plus ${multiplier} population standard deviations.`),
        barPrice("Bollinger middle", band.middle, `Mean of the last ${period} bar closes.`),
        barPrice("Bollinger lower", band.lower, `${period}-bar close mean minus ${multiplier} population standard deviations.`)
      );
    }
    const rsi = rsiPanel?.values[index];
    if (rsiPanel && rsi != null) {
      indicators.push({ series: rsiPanel.label, value: rsi, unit: "Index points (0–100)", basis: `${rsiPanel.period}-bar Wilder relative strength index of bar closes.` });
    }
    if (indicators.length > 0) {
      evidence.values = [...evidence.values, ...indicators];
      evidence.proof = historicalBarProof(symbol, timeframe, chartBars[0]!.bar.start, evidence.asOf!, "Open indicator input bars");
    }
  });

  const references = historicalPriceReferences(chartBars, stats, symbol, timeframe, width - padX, yForPrice);
  if (rsiPanel) {
    for (const [label, value, y] of [
      ["Overbought", 70, rsiPanel.overboughtY],
      ["Midline", 50, rsiPanel.midlineY],
      ["Oversold", 30, rsiPanel.oversoldY]
    ] as const) {
      references.push({
        id: `rsi-${label}`, label: `${rsiPanel.label} ${label}`, x: width - padX, y,
        asOf: "Fixed reference",
        values: [{ series: `${rsiPanel.label} ${label}`, value, unit: "Index points (0–100)", basis: "Fixed RSI reference level." }]
      });
    }
  }

  return {
    viewBox: `0 0 ${width} ${totalHeight}`,
    ariaLabel: `${symbol} ${timeframe} candlestick chart, ${n} bars from ${formatPrice(stats.low, symbol)} to ${formatPrice(stats.high, symbol)}.`,
    bars: candleBars,
    highGuideY: yForPrice(stats.high),
    lowGuideY: yForPrice(stats.low),
    guideX1: padX,
    guideX2: width - padX,
    highLabel: {
      value: formatPrice(stats.high, symbol),
      x: width - padX,
      y: Math.max(yForPrice(stats.high) - 4, 10)
    },
    lowLabel: {
      value: formatPrice(stats.low, symbol),
      x: width - padX,
      y: Math.min(yForPrice(stats.low) + 12, priceAreaHeight - 4)
    },
    volumeBars,
    priceAreaHeight,
    volumeAreaTop,
    geometry: {
      width,
      height: totalHeight,
      padX,
      slotWidth,
      priceAreaHeight
    },
    smaOverlays,
    bollingerOverlay,
    rsiPanel,
    references
  };
}

function hasIndicatorSeriesLength(
  indicators: CandlestickIndicatorSet | undefined,
  expectedLength: number
): indicators is CandlestickIndicatorSet {
  return indicators !== undefined
    && indicators.sma.every(({ values }) => values.length === expectedLength)
    && indicators.bollinger.length === expectedLength
    && indicators.rsi.length === expectedLength;
}

interface BuildSmaOverlaysInput {
  closes: number[];
  midXs: number[];
  yForPrice: (price: number) => number;
  precomputed?: CandlestickIndicatorSet;
}

const SMA_OVERLAY_DEFINITIONS: ReadonlyArray<{
  period: number;
  label: string;
  stroke: string;
}> = [
  { period: 20, label: "SMA 20", stroke: "var(--chart-sma-20, #5D7286)" },
  { period: 50, label: "SMA 50", stroke: "var(--chart-sma-50, #2E4B6E)" }
];

function buildSmaOverlays({ closes, midXs, yForPrice, precomputed }: BuildSmaOverlaysInput): CandlestickSmaOverlay[] {
  const overlays: CandlestickSmaOverlay[] = [];
  for (const def of SMA_OVERLAY_DEFINITIONS) {
    const values = (precomputed && smaSeriesForPeriod(precomputed, def.period)) ?? computeSimpleMovingAverage(closes, def.period);
    const points = values
      .map((value, i) =>
        value === null
          ? null
          : `${formatFixed(midXs[i]!, 2)},${formatFixed(yForPrice(value), 2)}`
      )
      .filter((p): p is string => p !== null)
      .join(" ");

    if (!points) continue;

    overlays.push({
      period: def.period,
      label: def.label,
      ariaLabel: `${def.period}-period simple moving average`,
      stroke: def.stroke,
      points,
      values
    });
  }
  return overlays;
}

interface BuildBollingerOverlayInput {
  closes: number[];
  midXs: number[];
  yForPrice: (price: number) => number;
  precomputedBands?: Array<BollingerBand | null> | null;
}

function buildBollingerOverlay({ closes, midXs, yForPrice, precomputedBands }: BuildBollingerOverlayInput): CandlestickBollingerOverlay | null {
  const period = CANDLESTICK_BOLLINGER_PERIOD;
  const multiplier = CANDLESTICK_BOLLINGER_MULTIPLIER;
  const bands = precomputedBands ?? computeBollingerBands(closes, period, multiplier);

  const upperPts: string[] = [];
  const lowerPts: string[] = [];
  const middlePts: string[] = [];
  const upperPathSegments: string[] = [];
  const lowerPathSegmentsReversed: string[] = [];

  for (let i = 0; i < bands.length; i++) {
    const band = bands[i];
    if (!band) continue;
    const x = formatFixed(midXs[i]!, 2);
    const upperY = formatFixed(yForPrice(band.upper), 2);
    const lowerY = formatFixed(yForPrice(band.lower), 2);
    const middleY = formatFixed(yForPrice(band.middle), 2);
    upperPts.push(`${x},${upperY}`);
    lowerPts.push(`${x},${lowerY}`);
    middlePts.push(`${x},${middleY}`);
    upperPathSegments.push(`${upperPathSegments.length === 0 ? "M" : "L"} ${x} ${upperY}`);
    lowerPathSegmentsReversed.unshift(`L ${x} ${lowerY}`);
  }

  if (upperPts.length === 0) return null;

  const bandPath = `${upperPathSegments.join(" ")} ${lowerPathSegmentsReversed.join(" ")} Z`;

  return {
    period,
    multiplier,
    label: `Bollinger (${period}, ${multiplier})`,
    ariaLabel: `${period}-period Bollinger Bands with ${multiplier} standard deviations`,
    stroke: "var(--chart-bollinger, #8C918F)",
    upperPoints: upperPts.join(" "),
    lowerPoints: lowerPts.join(" "),
    middlePoints: middlePts.join(" "),
    bandPath
  };
}

interface BuildRsiPanelInput {
  closes: number[];
  midXs: number[];
  areaTop: number;
  areaHeight: number;
  padX: number;
  width: number;
  precomputedRsi?: Array<number | null>;
}

function buildRsiPanel({
  closes,
  midXs,
  areaTop,
  areaHeight,
  padX,
  width,
  precomputedRsi
}: BuildRsiPanelInput): CandlestickRsiPanel | null {
  const period = CANDLESTICK_RSI_PERIOD;
  if (areaHeight <= 0) return null;

  const values = precomputedRsi ?? computeRsi(closes, period);
  const yForRsi = (rsi: number): number => areaTop + (1 - rsi / 100) * areaHeight;

  const pts: string[] = [];
  let lastValue: number | null = null;
  for (let i = 0; i < values.length; i++) {
    const v = values[i];
    if (v === null || !Number.isFinite(v)) continue;
    pts.push(`${formatFixed(midXs[i]!, 2)},${formatFixed(yForRsi(v), 2)}`);
    lastValue = v;
  }

  if (pts.length === 0) return null;

  const overboughtY = yForRsi(70);
  const oversoldY = yForRsi(30);
  const midlineY = yForRsi(50);
  const guideX1 = padX;
  const guideX2 = width - padX;
  const lastValueTone: CandlestickRsiPanel["lastValueTone"] =
    lastValue === null
      ? "neutral"
      : lastValue >= 70
        ? "overbought"
        : lastValue <= 30
          ? "oversold"
          : "neutral";

  return {
    period,
    label: `RSI ${period}`,
    ariaLabel: `${period}-period Relative Strength Index sub-panel`,
    areaTop,
    areaHeight,
    points: pts.join(" "),
    overboughtY,
    oversoldY,
    midlineY,
    guideX1,
    guideX2,
    overboughtLabel: { value: "70", x: width - padX, y: Math.max(overboughtY - 2, areaTop + 9) },
    oversoldLabel: { value: "30", x: width - padX, y: Math.min(oversoldY + 9, areaTop + areaHeight - 2) },
    lastValue,
    lastValueLabel: lastValue === null ? "-" : formatDecimal(lastValue, 1),
    lastValueTone,
    lastValueY: lastValue === null ? null : yForRsi(lastValue),
    values
  };
}

function formatChangeWithPct(change: number | null, pct: number | null): string {
  if (change === null || !Number.isFinite(change)) return "-";
  const sign = change > 0 ? "+" : change < 0 ? "" : "";
  const changeText = `${sign}${change.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 4 })}`;
  if (pct === null || !Number.isFinite(pct)) return changeText;
  const pctSign = pct > 0 ? "+" : pct < 0 ? "" : "";
  return `${changeText} (${pctSign}${pct.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}%)`;
}

function barPrice(series: string, value: number, basis: string): ChartEvidenceValue {
  return { series, value, unit: "Price per unit (currency unreported)", basis };
}

function historicalBarProof(symbol: string, timeframe: string, start: string, end: string, label: string) {
  const intervalMinutes = HISTORICAL_CHART_TIMEFRAMES.find(({ id }) => id === timeframe)?.intervalMinutes;
  if (!symbol || intervalMinutes === undefined) return null;
  return {
    label,
    href: historicalBarsEndpoint(symbol, {
      intervalMinutes,
      from: new Date(start).toISOString().slice(0, 10),
      to: new Date(end).toISOString().slice(0, 10)
    })
  };
}

function historicalBarEvidence(symbol: string, timeframe: string, bar: HistoricalBarPoint, index: number, values: ChartEvidenceValue[]): ChartEvidence {
  const adjustment = bar.isAdjusted === true ? "Adjusted prices." : bar.isAdjusted === false ? "Unadjusted prices." : "Price adjustment unreported or mixed.";
  const source = bar.source === "mixed" ? "Mixed source provenance" : bar.source ?? "Source unreported";
  return {
    id: `${symbol}:${timeframe}:${bar.start}:${index}`,
    label: `${symbol} historical bar`,
    asOf: bar.start,
    values,
    proof: historicalBarProof(symbol, timeframe, bar.start, bar.start, "Open stored bars for this date"),
    sourceDetail: `Bar start time. ${source}. ${adjustment}`
  };
}

function historicalPriceReferences(
  bars: ReturnType<typeof toChronologicalChartBars>, stats: HistoricalChartStats,
  symbol: string, timeframe: string, x: number, yFor: (value: number) => number
): HistoricalChartMark[] {
  return (["high", "low"] as const).flatMap((key) => {
    const value = stats[key];
    const match = bars.find(({ bar }) => bar[key] === value);
    if (value === null || !match) return [];
    const label = key === "high" ? "Window high" : "Window low";
    return [{
      ...historicalBarEvidence(symbol, timeframe, match.bar, 0, [barPrice(label, value, `Window ${key} across the stored bars.`)]),
      id: `${symbol}:${timeframe}:${key}`, label: `${symbol} ${label.toLowerCase()}`, x, y: yFor(value)
    }];
  });
}

export function buildHistoricalChartStatePanel({
  status,
  bars,
  symbol,
  activeTimeframe,
  errorMessage
}: {
  status: FetchStatus;
  bars: readonly HistoricalBarPoint[];
  symbol: string;
  activeTimeframe: HistoricalChartTimeframe;
  errorMessage: string | null;
}): HistoricalChartStatePanel | null {
  if (!symbol) {
    return {
      kind: "idle",
      role: "status",
      ariaLive: "polite",
      title: "Select a symbol",
      detail: "Choose a live quote symbol to load stored OHLCV bars.",
      retryLabel: null,
      retryAriaLabel: null,
      retryBusy: false,
      retryDisabled: true
    };
  }

  if (status === "loading") {
    return {
      kind: "loading",
      role: "status",
      ariaLive: "polite",
      title: `Loading ${activeTimeframe.label} bars`,
      detail: `Loading ${activeTimeframe.label} bars for ${symbol}.`,
      retryLabel: null,
      retryAriaLabel: null,
      retryBusy: true,
      retryDisabled: true
    };
  }

  if (status === "error" || status === "incomplete") {
    return {
      kind: "error",
      role: "alert",
      ariaLive: "assertive",
      title: status === "incomplete" ? "Historical query incomplete" : "Historical bars unavailable",
      detail: errorMessage ?? "Failed to load historical bars.",
      retryLabel: "Retry",
      retryAriaLabel: `Retry loading ${activeTimeframe.label} historical bars for ${symbol}`,
      retryBusy: false,
      retryDisabled: false
    };
  }

  if (status === "ready" && bars.length === 0) {
    return {
      kind: "empty",
      role: "status",
      ariaLive: "polite",
      title: "No stored bars",
      detail: `No stored trades found for ${symbol} over the last ${activeTimeframe.lookbackDays}d. Backfill historical data or stream live trades to populate the chart.`,
      retryLabel: "Check again",
      retryAriaLabel: `Check again for ${activeTimeframe.label} historical bars for ${symbol}`,
      retryBusy: false,
      retryDisabled: false
    };
  }

  return null;
}

export interface CompareSeriesInput {
  symbol: string;
  bars: readonly HistoricalBarPoint[];
  status: CompareSeriesStatus;
  isBase: boolean;
  color: string;
}

export function computePercentChangeSeries(
  bars: readonly HistoricalBarPoint[]
): Array<{ timestamp: number; changePct: number }> {
  return normalizeHistoricalBars(bars).map(({ timestamp, changePct }) => ({ timestamp, changePct }));
}

function normalizeHistoricalBars(bars: readonly HistoricalBarPoint[]) {
  const chronological = toChronologicalChartBars(bars);
  if (chronological.length === 0) return [];
  const base = chronological[0]!.bar.close;
  if (!Number.isFinite(base) || base === 0) return [];
  return chronological.map(({ bar, timestamp }) => ({
    bar,
    timestamp,
    changePct: ((bar.close - base) / base) * 100
  }));
}

export function buildCompareChartViewModel({
  baseSymbol,
  baseBars,
  compareSymbols,
  compareStates,
  timeframe
}: {
  baseSymbol: string;
  baseBars: readonly HistoricalBarPoint[];
  compareSymbols: readonly string[];
  compareStates: Record<string, { status: CompareSeriesStatus; bars: HistoricalBarPoint[] }>;
  timeframe: string;
}): CompareChartViewModel | null {
  const width = 900;
  const height = 220;
  const padX = 12;
  const padY = 18;

  const seriesInputs: CompareSeriesInput[] = [];
  seriesInputs.push({
    symbol: baseSymbol || "Symbol",
    bars: baseBars,
    status: baseBars.length === 0 ? "empty" : "ready",
    isBase: true,
    color: "var(--chart-up, currentColor)"
  });
  compareSymbols.forEach((sym, idx) => {
    const s = compareStates[sym];
    seriesInputs.push({
      symbol: sym,
      bars: s?.bars ?? [],
      status: s?.status ?? "loading",
      isBase: false,
      color: COMPARE_SERIES_COLORS[idx % COMPARE_SERIES_COLORS.length]!
    });
  });

  const seriesData = seriesInputs.map((input) => ({
    input,
    points: input.status === "ready" ? normalizeHistoricalBars(input.bars) : []
  }));

  const allPoints = seriesData.flatMap(({ points }) => points);
  if (allPoints.length === 0) return null;

  const minTs = Math.min(...allPoints.map((p) => p.timestamp));
  const maxTs = Math.max(...allPoints.map((p) => p.timestamp));
  const tsSpan = Math.max(1, maxTs - minTs);
  let minPct = Math.min(...allPoints.map((p) => p.changePct));
  let maxPct = Math.max(...allPoints.map((p) => p.changePct));
  if (minPct === maxPct) {
    minPct -= 1;
    maxPct += 1;
  }
  // Pad so the zero line is always visible
  minPct = Math.min(minPct, 0);
  maxPct = Math.max(maxPct, 0);
  const pctSpan = Math.max(maxPct - minPct, 0.01);

  const xFor = (ms: number) => padX + ((ms - minTs) / tsSpan) * (width - padX * 2);
  const yFor = (pct: number) => padY + (1 - (pct - minPct) / pctSpan) * (height - padY * 2);
  const zeroLineY = yFor(0);

  const seriesViewModels: CompareSeriesViewModel[] = seriesData.map(({ input, points }) => {
    if (points.length === 0) {
      const fallbackStatus: CompareSeriesStatus = input.status === "ready" ? "empty" : input.status;
      return {
        symbol: input.symbol,
        color: input.color,
        isBase: input.isBase,
        status: fallbackStatus,
        points: "",
        observations: [],
        lastChangePct: null,
        lastChangeLabel: fallbackStatus === "loading" ? "Loading…" : fallbackStatus === "error" ? "Error" : "-",
        lastChangeTone: "neutral",
        ariaLabel: `${input.symbol} ${fallbackStatus === "loading" ? "loading" : "no data"} on ${timeframe} comparison`
      };
    }
    const lastChangePct = points[points.length - 1]!.changePct;
    const tone: CompareSeriesViewModel["lastChangeTone"] =
      Math.abs(lastChangePct) < 1e-6 ? "neutral" : lastChangePct > 0 ? "positive" : "negative";
    const firstBar = points[0]!.bar;
    const observations = points.map(({ bar, timestamp, changePct }, index) => ({
      ...historicalBarEvidence(input.symbol, timeframe, bar, index, [{
        series: `${input.symbol} close change`, value: changePct, unit: "%",
        basis: `(${bar.close} − ${firstBar.close}) ÷ ${firstBar.close} × 100, relative to the first close in the displayed window.`
      }]),
      proof: historicalBarProof(input.symbol, timeframe, firstBar.start, bar.start, "Open comparison input bars"),
      x: xFor(timestamp), y: yFor(changePct)
    }));
    return {
      symbol: input.symbol,
      color: input.color,
      isBase: input.isBase,
      status: "ready",
      points: observations.map(({ x, y }) => `${formatFixed(x, 2)},${formatFixed(y, 2)}`).join(" "),
      observations,
      lastChangePct,
      lastChangeLabel: formatChangePct(lastChangePct),
      lastChangeTone: tone,
      ariaLabel: `${input.symbol} ${input.isBase ? "(base)" : ""} ${formatChangePct(lastChangePct)} change over ${timeframe}`.replace(/\s+/g, " ").trim()
    };
  });

  return {
    viewBox: `0 0 ${width} ${height}`,
    ariaLabel: `Normalized percent-change comparison over ${timeframe}: ${seriesViewModels.map((s) => s.symbol).join(", ")}`,
    width,
    height,
    padX,
    guideX1: padX,
    guideX2: width - padX,
    zeroLineY,
    highLabel: { value: formatChangePct(maxPct), x: width - padX, y: Math.max(yFor(maxPct) - 4, 12) },
    lowLabel: { value: formatChangePct(minPct), x: width - padX, y: Math.min(yFor(minPct) + 12, height - 4) },
    series: seriesViewModels
  };
}

export function buildHistoricalChartSparklineViewModel({
  bars,
  stats,
  symbol,
  timeframe
}: {
  bars: readonly HistoricalBarPoint[];
  stats: HistoricalChartStats;
  symbol: string;
  timeframe: string;
}): HistoricalChartSparklineViewModel | null {
  const width = 900;
  const height = 220;
  const padX = 12;
  const padY = 16;

  if (bars.length === 0 || stats.high === null || stats.low === null) {
    return null;
  }

  const chartBars = toChronologicalChartBars(bars);

  if (chartBars.length === 0) {
    return null;
  }

  const startMs = chartBars[0]!.timestamp;
  const endMs = chartBars[chartBars.length - 1]!.timestamp;
  const tsSpan = Math.max(1, endMs - startMs);
  const priceSpan = symbol.includes("/")
    ? Math.max(stats.high - stats.low, stats.high * 0.000001, Number.MIN_VALUE)
    : Math.max(stats.high - stats.low, stats.high * 0.0005, 0.01);
  const xFor = (ms: number) => padX + ((ms - startMs) / tsSpan) * (width - padX * 2);
  const yFor = (price: number) => padY + (1 - (price - stats.low!) / priceSpan) * (height - padY * 2);

  const observations = chartBars.map(({ bar, timestamp }, index) => ({
    ...historicalBarEvidence(symbol, timeframe, bar, index, [barPrice("Close", bar.close, "Last stored trade price in the bar.")]),
    x: xFor(timestamp), y: yFor(bar.close)
  }));
  const points = observations.map(({ x, y }) => `${formatFixed(x, 2)},${formatFixed(y, 2)}`).join(" ");
  const last = chartBars[chartBars.length - 1]!;
  const lastPoint = {
    x: xFor(last.timestamp),
    y: yFor(last.bar.close)
  };
  const baseY = formatFixed(height - padY, 2);
  const areaSegments = [`M ${formatFixed(xFor(chartBars[0]!.timestamp), 2)} ${baseY}`];

  for (const { bar, timestamp } of chartBars) {
    areaSegments.push(`L ${formatFixed(xFor(timestamp), 2)} ${formatFixed(yFor(bar.close), 2)}`);
  }

  areaSegments.push(`L ${formatFixed(lastPoint.x, 2)} ${baseY} Z`);

  return {
    width,
    height,
    viewBox: `0 0 ${width} ${height}`,
    ariaLabel: `${symbol} ${timeframe} closing prices, ${chartBars.length} bars from ${formatPrice(stats.low, symbol)} to ${formatPrice(stats.high, symbol)}.`,
    highGuideY: yFor(stats.high),
    lowGuideY: yFor(stats.low),
    guideX1: padX,
    guideX2: width - padX,
    areaPath: areaSegments.join(" "),
    points,
    lastPoint,
    highLabel: {
      value: formatPrice(stats.high, symbol),
      x: width - padX,
      y: Math.max(yFor(stats.high) - 4, 12)
    },
    lowLabel: {
      value: formatPrice(stats.low, symbol),
      x: width - padX,
      y: Math.min(yFor(stats.low) + 12, height - 4)
    },
    stroke: chartStroke(stats.change),
    observations: [...observations, ...historicalPriceReferences(chartBars, stats, symbol, timeframe, width - padX, yFor)]
  };
}

export function computeChartStats(bars: readonly HistoricalBarPoint[]): HistoricalChartStats {
  const chartBars = toChronologicalChartBars(bars);

  if (chartBars.length === 0) {
    return {
      open: null,
      high: null,
      low: null,
      last: null,
      vwap: null,
      volume: 0,
      change: null,
      changePct: null
    };
  }

  const open = chartBars[0]!.bar.open;
  const last = chartBars[chartBars.length - 1]!.bar.close;
  let high = -Infinity;
  let low = Infinity;
  const quantities: number[] = [];
  let pxVolume = 0;
  let hasEveryVwap = true;

  for (const { bar } of chartBars) {
    if (bar.high > high) high = bar.high;
    if (bar.low < low) low = bar.low;
    if (Number.isFinite(bar.volume) && bar.volume > 0) {
      quantities.push(bar.volume);
      if (Number.isFinite(bar.vwap) && bar.vwap > 0) {
        pxVolume += bar.vwap * bar.volume;
      } else if ((bar.vwap == null || bar.vwap === 0) && bar.tradeCount === 1 && bar.open > 0
        && bar.open === bar.high && bar.open === bar.low && bar.open === bar.close) {
        // A single observed execution has one price. A close alone cannot recover a missing VWAP.
        pxVolume += bar.open * bar.volume;
      } else {
        hasEveryVwap = false;
      }
    }
  }

  const change = last - open;
  const changePct = open !== 0 ? (change / open) * 100 : null;
  const volume = sumAmounts(quantities);
  const vwap = volume > 0 && hasEveryVwap ? pxVolume / volume : null;

  return {
    open,
    high: Number.isFinite(high) ? high : null,
    low: Number.isFinite(low) ? low : null,
    last,
    vwap,
    volume,
    change,
    changePct
  };
}

function toChronologicalChartBars(bars: readonly HistoricalBarPoint[]) {
  return bars
    .map((bar) => ({ bar, timestamp: new Date(bar.start).getTime() }))
    .filter((entry) =>
      Number.isFinite(entry.timestamp) &&
      Number.isFinite(entry.bar.open) &&
      Number.isFinite(entry.bar.high) &&
      Number.isFinite(entry.bar.low) &&
      Number.isFinite(entry.bar.close)
    )
    .sort((left, right) => left.timestamp - right.timestamp);
}

/** Chronological close prices in the same order the candlestick builder uses. */
export function toChronologicalCloses(bars: readonly HistoricalBarPoint[]): number[] {
  return toChronologicalChartBars(bars).map(({ bar }) => bar.close);
}

/**
 * Collision-free key for the finite close-price sequence consumed by the indicator worker.
 * JavaScript's canonical number text round-trips every finite IEEE-754 value; explicit `-0`
 * handling keeps the remaining distinct bit-level value from collapsing into positive zero.
 */
export function candlestickIndicatorKey(closes: readonly number[]): string {
  return `v2:${closes.length}:${closes
    .map((close) => Object.is(close, -0) ? "-0" : close.toString())
    .join(",")}`;
}

export function formatIntervalLabel(intervalMinutes: number): string {
  if (intervalMinutes < 60) return `${intervalMinutes}m`;
  if (intervalMinutes === 60) return "1h";
  if (intervalMinutes < 1440) return `${intervalMinutes / 60}h`;
  if (intervalMinutes === 1440) return "1d";
  return `${formatDecimal(intervalMinutes / 1440, 1)}d`;
}

function formatDateForRequest(date: Date): string {
  return date.toISOString().slice(0, 10);
}

function chartStroke(change: number | null): string {
  if (change === null) return "var(--chart-bench)";
  if (change > 0) return "var(--chart-up)";
  if (change < 0) return "var(--chart-dn)";
  return "var(--chart-bench)";
}

function chartChangeToneClass(change: number | null): string {
  if (change === null) return "text-foreground";
  if (change > 0) return "text-success";
  if (change < 0) return "text-danger";
  return "text-foreground";
}

function formatPrice(value: number | null | undefined, symbol: string): string {
  if (value === null || value === undefined || !Number.isFinite(value)) return "-";
  return formatMarketPrice(value, symbol);
}

function formatChange(value: number | null, symbol: string): string {
  if (value === null || !Number.isFinite(value)) return "-";
  const sign = value > 0 ? "+" : "";
  return `${sign}${formatMarketPrice(value, symbol)}`;
}

function formatChangePct(value: number | null): string {
  if (value === null || !Number.isFinite(value)) return "-";
  const sign = value > 0 ? "+" : "";
  return `${sign}${value.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}%`;
}

function formatVolume(value: number): string {
  if (!Number.isFinite(value) || value <= 0) return "-";
  if (value >= 1_000_000) return `${formatDecimal(value / 1_000_000, 2)}M`;
  if (value >= 1_000) return `${formatDecimal(value / 1_000, 1)}K`;
  return formatMarketSize(value);
}
