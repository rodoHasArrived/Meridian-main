// Stored versions of daily bars (`/bar-versions`). Separate from strategy-builder.types.ts, which is at the
// file-size limit.
/** One stored version of a daily bar. */
export interface StrategyBuilderBarVersion {
  open: number;
  high: number;
  low: number;
  close: number;
  volume: number;
  volumeStatus?: "Available" | "Unavailable" | "NotApplicable";
  /** The host sends these decimals as text so distinct revisions stay distinct. */
  exactVolume?: string | null;
  vwapText?: string | null;
  aggregateWindow?: {
    feed?: string | null;
    delayed?: boolean;
    tradeCount?: number | null;
    volumeSession?: string | null;
    priceSession?: string | null;
    vwapSession?: string | null;
  } | null;
  /** Null when the bar was stored without a receipt time. */
  receivedAtUtc: string | null;
  /** Whether a run over the requested days and cutoff reads it. */
  used: boolean;
  /** A conflict prevents this series selection from being admitted for a run. */
  selectedWithinSeries?: boolean;
  afterCutoff: boolean;
}

/** A session one source reported more than once with different values. */
export interface StrategyBuilderChangedBar {
  symbol: string;
  session: string;
  source: string;
  priceBasis: string;
  isAdjusted?: boolean | null;
  projectionProblem?: string | null;
  /** Oldest first. None is used when the source dropped the session from a later download of the whole series. */
  versions: StrategyBuilderBarVersion[];
}

export interface StrategyBuilderBarVersions {
  /** All that were found; `bars` lists the latest 500. */
  changedSessions: number;
  bars: StrategyBuilderChangedBar[];
  error?: string | null;
}
