import type { ArrangementDiagnostic } from "./financial-arrangement.types";

/** Liquidity amounts are exact decimal strings, as on every account oversight route. */
export interface OverlayLiquidity { minimumCash: string; minimumCashDate: string; firstBreachDate: string | null; additionalFundingRequired: string }
export interface ArrangementCurrencyOverlay {
  currency: string;
  minimumCashThreshold: string;
  hypotheticalReceipts: string;
  hypotheticalPayments: string;
  forecast: OverlayLiquidity;
  withArrangements: OverlayLiquidity;
  additionalFundingChange: string;
}
export interface ArrangementCashOverlay {
  snapshotId: string;
  asOfDate: string;
  through: string;
  currencies: ArrangementCurrencyOverlay[];
  arrangements: { index: number; name: string; included: boolean; excludedContingencies: string[]; diagnostics: ArrangementDiagnostic[] }[];
  diagnostics: ArrangementDiagnostic[];
  changesForecast: boolean;
}
