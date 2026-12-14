import { isFinancialValue } from "@/lib/financial-value";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { resolveKpi, type ResolvedKpi } from "@/lib/kpi-registry";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { presentMarkFreshness } from "@/lib/mark-freshness";
import type { PortfolioWorkspaceResponse, TradingPosition } from "@/types";

/**
 * One figure in a holdings row. `display` is "—" when the value does not exist, and `reason` then
 * says why, for a tooltip. A stale figure keeps its last recorded value and says how old it is.
 */
export interface HoldingFigure {
  display: string;
  reason: string | null;
  stale: boolean;
  /** Mark status beside a retained value. Missing assessments never imply a current or stale mark. */
  staleLabel: string | null;
}

export interface HoldingsModelRow {
  /** ISO currency of the holding's amounts, or null when the source did not supply one. */
  currencyCode: string | null;
  currency: HoldingFigure;
  marketValue: HoldingFigure;
  weight: HoldingFigure;
  /** Absolute exposure as a plain decimal, the amount this holding adds to the headline total. */
  exposureAmount: string | null;
}

/**
 * The single source for holdings figures. The holdings table, the headline figures and the holding
 * detail panel all read from this model, so they cannot show different answers for one portfolio.
 */
export interface HoldingsModel {
  rows: HoldingsModelRow[];
  totalExposure: ResolvedKpi;
  totalUnrealizedPnl: ResolvedKpi;
  openPositions: ResolvedKpi;
}

export const MISSING_FIGURE = "—";

const present = (display: string, reason: string | null = null): HoldingFigure => ({ display, reason, stale: false, staleLabel: null });
const missing = (reason: string): HoldingFigure => ({ display: MISSING_FIGURE, reason, stale: false, staleLabel: null });

function resolveCurrency({ currency }: TradingPosition): string | null {
  const code = typeof currency === "string" ? currency.trim().toUpperCase() : "";
  return /^[A-Z]{3}$/.test(code) ? code : null;
}

function marketValueFigure(position: TradingPosition, currency: string | null): HoldingFigure {
  if (!isExactDecimal(position.marketValue)) {
    return missing("The source did not supply an exact market value for this holding.");
  }

  // The source supplies the signed value, already adjusted for the instrument quotation and multiplier.
  const display = formatFinancialValue({ exactValue: position.marketValue, currency, availability: "Complete" }, "money");
  const assessment = position.markFreshness;
  const mark = presentMarkFreshness(assessment);
  if (!mark.reviewRequired) return present(display);

  if (!assessment) return { ...present(display, mark.reason), staleLabel: "Freshness unknown" };
  const { observedOn, blockReason } = assessment;
  if (assessment.status === "Stale") {
    return {
      display,
      reason: blockReason || "The last recorded mark is stale.",
      stale: true,
      staleLabel: observedOn ? `Stale · priced ${observedOn}` : "Stale · observation date unavailable"
    };
  }
  return {
    ...present(display, blockReason || "The source flagged this mark for review."),
    staleLabel: observedOn ? `Review required · observed ${observedOn}` : "Review required"
  };
}

function weightFigure({ weight, weightBasis }: TradingPosition): HoldingFigure {
  if (!weight?.trim() || !weightBasis?.trim()) {
    return missing("The source did not supply both a weight and its calculation basis.");
  }
  return present(weight.trim(), weightBasis.trim());
}

/** The same scoped financial evidence as the headline, with all retained decimal places. */
export function totalExposureAmount(total: ResolvedKpi): string | null {
  const value = total.financialValue;
  return total.id === "portfolio.total-exposure" && total.status === "available" && isFinancialValue(value)
    ? value.exactValue ?? null : null;
}

export function buildHoldingsModel(portfolio: PortfolioWorkspaceResponse | null | undefined): HoldingsModel {
  const models = { portfolio: portfolio ?? null };
  const totalExposure = resolveKpi("portfolio.total-exposure", models);
  const rows = (portfolio?.positions ?? []).map((position): HoldingsModelRow => {
    const currencyCode = resolveCurrency(position);
    return {
      currencyCode,
      currency: currencyCode ? present(currencyCode) : missing("The source did not supply a currency for this holding."),
      marketValue: marketValueFigure(position, currencyCode),
      weight: weightFigure(position),
      exposureAmount: isExactDecimal(position.exposureExact) && !position.exposureExact.startsWith("-")
        ? position.exposureExact : null
    };
  });
  return {
    rows,
    totalExposure,
    totalUnrealizedPnl: resolveKpi("portfolio.unrealized-pnl", models),
    openPositions: resolveKpi("portfolio.open-positions", models)
  };
}

/** The row figures as the holdings table and the holding detail panel display them. */
export function holdingRowFigures(row: HoldingsModelRow) {
  return {
    marketValue: row.marketValue.display,
    marketValueFigure: row.marketValue,
    currency: row.currencyCode,
    currencyFigure: row.currency,
    weight: row.weight.display,
    weightFigure: row.weight,
    weightBasis: row.weight.reason,
    exposureAmount: row.exposureAmount
  };
}

/** The headline total exposure, restated under the holdings table from the same model. */
export interface HoldingsTotalLine { exposure: string; exposureAmount: string | null; currency: string | null; reason: string | null }

export function holdingsTotalLine({ totalExposure }: HoldingsModel): HoldingsTotalLine {
  const unavailable = totalExposure.status === "unavailable";
  // The table has no separate KPI caption. Keep any coverage or stale warning beside the figure.
  const display = [totalExposure.value, totalExposure.delta].filter(Boolean).join(" · ");
  return {
    exposure: unavailable ? MISSING_FIGURE : display,
    exposureAmount: totalExposureAmount(totalExposure),
    currency: totalExposure.currency ?? null,
    reason: unavailable ? totalExposure.delta || "Total exposure is unavailable." : null
  };
}
