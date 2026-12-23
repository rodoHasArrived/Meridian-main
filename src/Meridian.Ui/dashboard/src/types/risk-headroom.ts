/** Room left before each risk limit (`GET /api/risk/headroom`). Mirrors `RiskHeadroomDtos` in `Meridian.Contracts.Workstation`. */

export type RiskHeadroomStatus = "measured" | "not-configured" | "per-order" | "unavailable";
export type RiskHeadroomUnit = "money" | "percent" | "quantity" | "orders-per-minute";

export interface RiskHeadroomLimit {
  ruleName: string;
  measure: string;
  /** Symbol the reading is for; null for a book-wide limit or a hidden symbol. */
  subject: string | null;
  status: RiskHeadroomStatus;
  unit: RiskHeadroomUnit;
  limitValue: number | null;
  usedValue: number | null;
  /** Negative when the limit is exceeded. */
  remainingValue: number | null;
  utilizationPercent: number | null;
  /** The remaining room as money, for a limit expressed as a percentage. */
  remainingMoney: number | null;
  isAtLimit: boolean;
  severity: string | null;
  note: string | null;
}

export interface RiskHeadroomNotice {
  ruleName: string;
  summary: string;
}

export interface RiskHeadroomBoard {
  asOf: string;
  currency: string | null;
  symbolsHidden: boolean;
  limits: RiskHeadroomLimit[];
  omittedSymbolRows: number;
  notices: RiskHeadroomNotice[];
}
