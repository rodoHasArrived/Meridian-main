// Wire types of the Strategy Builder disputed-day study. Kept apart from strategy-builder.types.ts,
// which is at the file-size limit.
import type { StrategyBuilderBacktestRequest, StrategyBuilderValidation } from "./strategy-builder.types";
import type { StrategyBuilderProviderAgreement } from "./strategy-builder-provider-sensitivity.types";

// --- Which disputed days changed the result (`/provider-sensitivity/days`) ---

export interface StrategyBuilderDecisiveDaysRequest {
  backtest: StrategyBuilderBacktestRequest;
  /** Every run reads this source, except on the replaced days. */
  baseSource: string;
  /** The replaced days are read from this source. */
  otherSource: string;
  priceToleranceBasisPoints?: number;
}

export interface StrategyBuilderDisputedClose {
  alias: string;
  symbol: string;
  baseClose: number;
  otherClose: number;
  differenceBasisPoints: number;
}

export interface StrategyBuilderDecisiveDay {
  date: string;
  prices: StrategyBuilderDisputedClose[];
  /** Null, like every figure here, when this day's run failed. */
  netPnl?: number | null;
  /** Net P&L with only this day replaced, less the base run's. */
  effect?: number | null;
  agreement?: StrategyBuilderProviderAgreement | null;
  netPnlSignDiffers?: boolean | null;
  error?: string | null;
}

export interface StrategyBuilderDecisiveDaysResponse {
  validation: StrategyBuilderValidation;
  priceToleranceBasisPoints: number;
  error?: string | null;
  baseSource?: string | null;
  otherSource?: string | null;
  disputedDays?: number | null;
  sharedDays?: number | null;
  oneSidedDays?: number | null;
  baseNetPnl?: number | null;
  otherNetPnl?: number | null;
  /** The other source's net P&L less the base source's. */
  totalDifference?: number | null;
  /** Largest effect first, unknown effects last. Null when the study did not run. */
  days?: StrategyBuilderDecisiveDay[] | null;
  /** Null when the run with every disputed day replaced failed. */
  allDaysEffect?: number | null;
  allDaysAgreement?: StrategyBuilderProviderAgreement | null;
  sumOfDayEffects?: number | null;
  /** Also holds the effect of any day whose own run failed. */
  actingTogether?: number | null;
  outsideDisputedDays?: number | null;
  /** When too many days are disputed, a tolerance that leaves few enough. */
  toleranceForLimit?: number | null;
  warnings?: string[] | null;
  datasetIdentity?: string | null;
}
