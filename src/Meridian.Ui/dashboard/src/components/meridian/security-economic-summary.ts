/**
 * Plain-language economic summary of a security's declared terms (Security Master review D4, Priority 3).
 * It reads only what the terms declare, names each rate's unit, and flags what it cannot interpret, so a
 * reviewer can catch a unit or convention error at a glance before approving a creation draft.
 */

import { ExactJsonNumber } from "@/lib/exact-json";

export interface EconomicSummary {
  /** One paragraph built from the declared facts, for example "Pays SOFR + 1.25% quarterly, Act/360…". */
  sentence: string;
  /** Facts the summary could not interpret safely, such as a rate whose unit is not declared. */
  warnings: string[];
}

type Terms = Record<string, unknown>;

const RATE_UNITS = new Set(["Fraction", "Percent", "BasisPoints"]);

function text(terms: Terms, ...keys: string[]): string | null {
  for (const key of keys) {
    const match = Object.keys(terms).find((candidate) => candidate.toLowerCase() === key.toLowerCase());
    const value = match === undefined ? undefined : terms[match];
    if (typeof value === "string" && value.trim() !== "") return value.trim();
    if (typeof value === "number" && Number.isFinite(value)) return String(value);
    if (value instanceof ExactJsonNumber) return value.text;
    if (typeof value === "boolean") return String(value);
  }
  return null;
}

function num(terms: Terms, ...keys: string[]): number | null {
  const raw = text(terms, ...keys);
  if (raw === null) return null;
  const parsed = Number(raw.replace(/,/g, ""));
  return Number.isFinite(parsed) ? parsed : null;
}

function percent(value: number): string {
  return `${(Math.round(value * 1_000_000) / 10_000).toString()}%`;
}

/** The record-declared unit for coupon-style rates, when the terms declare one. */
function declaredRateUnit(terms: Terms): string | null {
  const conventions = Object.entries(terms).find(([key]) => key.toLowerCase() === "scheduleconventions")?.[1];
  if (conventions && typeof conventions === "object") {
    const unit = text(conventions as Terms, "couponRateUnit", "rateUnit");
    if (unit && RATE_UNITS.has(unit)) return unit;
  }
  const flat = text(terms, "couponRateUnit", "rateUnit");
  return flat && RATE_UNITS.has(flat) ? flat : null;
}

/** A rate in the declared unit, shown as a percentage; null with a warning when the unit is unknown. */
function rate(value: number, unit: string | null, label: string, warnings: string[], recorded: string | null = null): string {
  switch (unit) {
    case "Fraction":
      return percent(value);
    case "Percent":
      return percent(value / 100);
    case "BasisPoints":
      return percent(value / 10_000);
    default:
      warnings.push(`${label} ${recorded ?? value} has no declared unit; confirm whether it is a fraction, a percent or basis points.`);
      return `${recorded ?? value} (unit not declared)`;
  }
}

function frequencyWord(frequency: string): string {
  const normalized = frequency.toLowerCase().replace(/[\s_-]/g, "");
  const words: Record<string, string> = {
    annual: "annually", annually: "annually", yearly: "annually",
    semiannual: "semi-annually", semiannually: "semi-annually",
    quarterly: "quarterly", monthly: "monthly", weekly: "weekly", daily: "daily"
  };
  return words[normalized] ?? frequency;
}

function couponClause(terms: Terms, warnings: string[]): string | null {
  const couponType = text(terms, "couponType", "rateType");
  const unit = declaredRateUnit(terms);
  const fixedKeys = ["couponRate", "interestRate", "fixedRate"];
  const fixedRate = num(terms, ...fixedKeys);
  const index = text(terms, "floatingIndex", "referenceRate", "index");
  const spreadBps = num(terms, "spreadBps", "marginBps");

  if (couponType?.toLowerCase() === "zerocoupon") return "Pays no coupon (zero coupon)";

  if (couponType?.toLowerCase() === "floating" || (index && fixedRate === null)) {
    if (!index) {
      warnings.push("A floating coupon declares no index.");
    }
    const spread = spreadBps === null || spreadBps === 0
      ? ""
      : `${spreadBps < 0 ? " − " : " + "}${percent(Math.abs(spreadBps) / 10_000)}`;
    return `Pays ${index ?? "an undeclared index"}${spread}`;
  }

  if (fixedRate !== null) return `Pays ${rate(fixedRate, unit, "The coupon rate", warnings, text(terms, ...fixedKeys))} fixed`;
  return null;
}

/**
 * Builds the summary from the create request's asset class, common terms and asset-specific terms. It
 * never guesses a unit: an undeclared one is called out as a warning instead.
 */
export function buildEconomicSummary(
  assetClass: string,
  commonTerms: Terms,
  assetTerms: Terms
): EconomicSummary {
  const warnings: string[] = [];
  const parts: string[] = [];
  const currency = text(commonTerms, "currency");

  const coupon = couponClause(assetTerms, warnings);
  if (coupon) {
    const details: string[] = [];
    const frequency = text(assetTerms, "paymentFrequency", "couponFrequency");
    if (frequency) details.push(frequencyWord(frequency));
    const dayCount = text(assetTerms, "dayCount", "dayCountConvention");
    if (dayCount) details.push(dayCount);
    let clause = details.length > 0 ? `${coupon} ${details.join(", ")}` : coupon;

    const unit = declaredRateUnit(assetTerms);
    const floor = num(assetTerms, "floorRate", "floor");
    const cap = num(assetTerms, "capRate", "cap");
    if (floor !== null) clause += `, floored at ${rate(floor, unit, "The floor", warnings)}`;
    if (cap !== null) clause += `, capped at ${rate(cap, unit, "The cap", warnings)}`;
    parts.push(clause);
  }

  const par = num(assetTerms, "par", "faceValue", "principal", "notional");
  if (par !== null) parts.push(`${currency ? `${currency} ` : ""}${par.toLocaleString("en-US")} face`);
  const maturity = text(assetTerms, "maturity", "maturityDate", "expiry", "expiration");
  if (maturity) parts.push(`matures ${maturity}`);
  const shareClass = text(assetTerms, "shareClass");
  if (shareClass && !coupon) parts.push(`${shareClass} shares`);

  if (parts.length === 0) {
    const sentence = `${assetClass}${currency ? ` in ${currency}` : ""}; no economic terms are declared yet.`;
    return { sentence, warnings };
  }

  const lead = currency && !parts.some((part) => part.startsWith(`${currency} `)) ? ` (${currency})` : "";
  const sentence = `${assetClass}${lead}: ${parts.join("; ")}.`;
  return { sentence, warnings };
}
