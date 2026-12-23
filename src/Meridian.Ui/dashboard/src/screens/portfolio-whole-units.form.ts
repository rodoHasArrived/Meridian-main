// Pure editor state for the whole-unit allocation. Only the single-value fields are read here; the asset
// table goes to the host as typed, which reads it, checks price age and does all arithmetic.
import { utcInstantFromLocalInput } from "@/lib/bond-decimal-format";
import type { ExecutionBlotterSnapshot } from "@/types/execution-blotter.types";
import type { WholeUnitAllocationPreviewRequest } from "@/types/whole-unit-allocation";

export interface WholeUnitsForm {
  currency: string;
  availableCash: string;
  minimumCash: string;
  assetTable: string;
  pricesAsOf: string;
  priceSource: string;
  maximumPriceAgeHours: string;
  acceptUncheckedPrices: boolean;
  allowSales: boolean;
  saleProceedsFundPurchases: boolean;
  allowShortPositions: boolean;
  shortMarginPercent: string;
  grossExposurePercent: string;
}

export const EMPTY_WHOLE_UNITS_FORM: WholeUnitsForm = {
  currency: "USD",
  availableCash: "",
  minimumCash: "",
  assetTable: "",
  pricesAsOf: "",
  priceSource: "",
  maximumPriceAgeHours: "24",
  acceptUncheckedPrices: false,
  allowSales: false,
  saleProceedsFundPurchases: false,
  allowShortPositions: false,
  shortMarginPercent: "150",
  grossExposurePercent: "100"
};

export type ParsedWholeUnits =
  | { ok: true; request: WholeUnitAllocationPreviewRequest }
  | { ok: false; problems: string[] };

export function parseWholeUnitsForm(form: WholeUnitsForm): ParsedWholeUnits {
  const problems: string[] = [];
  const amount = (text: string, label: string, fallback?: number): number => {
    const cleaned = text.trim().replace(/%$/, "").trim();
    if (!cleaned && fallback !== undefined) return fallback;
    // A comma is accepted only between groups of three digits, so a decimal comma is refused instead of read as thousands.
    const value = /^(\d{1,3}(,\d{3})+|\d+)(\.\d+)?$/.test(cleaned) ? Number(cleaned.replace(/,/g, "")) : NaN;
    if (Number.isFinite(value)) return value;
    problems.push(`${label} must be a number of zero or more.`);
    return 0;
  };
  // Dividing in binary would turn 110% into 1.1000000000000001 and move an exactly met limit.
  const fraction = (text: string, label: string) => Number((amount(text, label) / 100).toPrecision(12));
  const currency = form.currency.trim().toUpperCase();
  if (!/^[A-Z]{3}$/.test(currency)) problems.push("Currency must be a three-letter code such as USD.");
  if (!form.assetTable.trim()) problems.push("Add the asset table: a header line, then one line per asset.");
  const pricesAsOf = form.pricesAsOf.trim() ? utcInstantFromLocalInput(form.pricesAsOf) : null;
  if (pricesAsOf && Number.isNaN(Date.parse(pricesAsOf))) problems.push("Prices observed at must be a valid date and time.");

  const request: WholeUnitAllocationPreviewRequest = {
    currency,
    availableCash: amount(form.availableCash, "Settled cash"),
    assetTable: form.assetTable,
    minimumCash: amount(form.minimumCash, "Cash to keep", 0),
    allowSales: form.allowSales,
    saleProceedsFundPurchases: form.allowSales && form.saleProceedsFundPurchases,
    allowShortPositions: form.allowSales && form.allowShortPositions,
    shortMarginRate: null,
    maximumGrossExposure: null,
    pricesAsOf,
    priceSource: form.priceSource.trim() || null,
    maximumPriceAgeHours: form.acceptUncheckedPrices ? null : amount(form.maximumPriceAgeHours, "Oldest price accepted"),
    acceptUncheckedPrices: form.acceptUncheckedPrices
  };
  if (request.allowShortPositions) {
    request.shortMarginRate = fraction(form.shortMarginPercent, "Short margin");
    request.maximumGrossExposure = fraction(form.grossExposurePercent, "Largest gross exposure");
  }
  return problems.length > 0 ? { ok: false, problems } : { ok: true, request };
}

/**
 * A table to complete from the execution blotter. Weights are left empty on purpose: what to hold is the operator's
 * decision. Only outright equity rows are taken, because other rows' quantity times price is not their value.
 */
export function assetTableFromBlotter(blotter: ExecutionBlotterSnapshot): { text: string; taken: number; skipped: number } {
  const equities = blotter.positions.filter(position => position.assetClass.toLowerCase() === "equity" && position.quantity !== 0);
  const rows = equities.map(position =>
    `${position.symbol.toUpperCase()}, , ${position.marketPrice > 0 ? position.marketPrice : ""}, ${position.quantity}`);
  return { text: ["asset, weight, price, held", ...rows].join("\n"), taken: equities.length, skipped: blotter.positions.length - equities.length };
}
