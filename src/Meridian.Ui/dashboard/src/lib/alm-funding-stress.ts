import type { AlmAlternativeResult, AlmFundingStress } from "@/types/asset-liability.types";
import { equalExactDecimals, parseExactDecimal, subtractExactDecimals } from "./exact-financial-value";
import { isIsoDate } from "./reporting-periods";

export function stressLevers(stress: AlmFundingStress) {
  const levers = [
    stress.projectedLiabilityIncreasePercent && Number(stress.projectedLiabilityIncreasePercent) !== 0 ? `projected liabilities +${stress.projectedLiabilityIncreasePercent}%` : null,
    stress.projectedLiabilityAccelerationDays ? `projected payments ${stress.projectedLiabilityAccelerationDays} days earlier` : null,
    stress.assetReceiptDelayDays ? `receipts ${stress.assetReceiptDelayDays} days late` : null,
    stress.defaultedSecurityIds?.length ? `${new Set(stress.defaultedSecurityIds).size} security ID(s) selected for default, no recovery` : null,
    stress.excludeForecastReceipts ? "forecast receipts removed" : null
  ].filter(Boolean);
  return levers.join(" · ");
}

type StressPair = NonNullable<AlmAlternativeResult["fundingStressComparisons"]>[number];

function validAmount(value: StressPair["baseClosing"] | undefined) {
  // Do not compare a legacy JSON number unless it is a safe integer.
  return typeof value === "number" ? Number.isSafeInteger(value) : parseExactDecimal(value) !== null;
}

/** Both legs use the same hypothetical stress, currency and horizon. */
export function compareFundingStress(pair: StressPair) {
  const { baseFirstShortfall: before, alternativeFirstShortfall: after, baseClosing, alternativeClosing } = pair;
  if (!pair.isComplete || !validAmount(baseClosing) || !validAmount(alternativeClosing)
    || (before !== null && !isIsoDate(before)) || (after !== null && !isIsoDate(after))) return null;

  const change = subtractExactDecimals(alternativeClosing, baseClosing);
  if (change === null) return null;
  if (before === null) return { change, timing: after === null ? "Neither breaches" : "New shortfall" };
  if (after === null) return { change, timing: "Shortfall avoided" };
  if (before === after) return { change, timing: "Same first breach" };

  // ISO calendar dates at UTC midnight avoid local daylight-saving offsets.
  const days = (Date.parse(after) - Date.parse(before)) / 86_400_000;
  return { change, timing: `${Math.abs(days)} ${Math.abs(days) === 1 ? "day" : "days"} ${days < 0 ? "earlier" : "later"}` };
}

/** The engine already rounds required top-ups upward in native minor units. */
export function fundingChange(pair: StressPair) {
  const { baseRequiredFunding: base, alternativeRequiredFunding: alternative, requiredFundingChange: reported } = pair;
  if (!compareFundingStress(pair) || !validAmount(base) || !validAmount(alternative)) return null;
  const before = parseExactDecimal(base);
  const after = parseExactDecimal(alternative);
  if (!before || !after || before.coefficient < 0n || after.coefficient < 0n
    || (before.coefficient === 0n) !== (pair.baseFirstShortfall === null)
    || (after.coefficient === 0n) !== (pair.alternativeFirstShortfall === null)) return null;
  const change = subtractExactDecimals(alternative, base);
  return reported == null || (validAmount(reported) && equalExactDecimals(change, reported)) ? change : null;
}

// Never infer an initial installment from a historical total or a closing balance.
export function initialFunding(amount: StressPair["baseInitialFunding"], total: StressPair["baseRequiredFunding"],
  breach: string | null, start: string, end: string) {
  if (!validAmount(amount) || !validAmount(total)) return null;
  const initial = parseExactDecimal(amount);
  if (!initial) return null;
  if (breach === null) return initial.coefficient === 0n && equalExactDecimals(total, "0") ? amount : null;
  if (!isIsoDate(breach) || !isIsoDate(start) || !isIsoDate(end) || breach < start || breach > end || initial.coefficient <= 0n) return null;
  const remaining = parseExactDecimal(subtractExactDecimals(total, amount));
  return remaining && remaining.coefficient >= 0n ? amount : null;
}

// Called only for validated funding pairs. Earlier snapshots retain amounts without dates.
export function fullFundingDate(date: string | null | undefined, breach: string | null, start: string, end: string) {
  if (breach === null) return "No top-up";
  return date && isIsoDate(date) && isIsoDate(breach) && isIsoDate(start) && isIsoDate(end)
    && start <= breach && breach <= date && date <= end ? date : "Date unavailable";
}

type Peak = { amount: string; stresses: string[] };

function includeStress(peak: Peak | undefined, amount: string, name: string): Peak {
  if (!peak) return { amount, stresses: [name] };
  const difference = subtractExactDecimals(amount, peak.amount);
  if (equalExactDecimals(amount, peak.amount)) peak.stresses.push(name);
  else if (difference && !difference.startsWith("-")) return { amount, stresses: [name] };
  return peak;
}

/** Compare independent maxima over the same named stresses. Never pool currencies or sum scenarios. */
export function fundingPeaks(pairs: readonly StressPair[]) {
  const names = new Set(pairs.map(p => p.definition.name));
  const currencies = new Map<string, StressPair[]>();
  for (const pair of pairs) {
    const group = currencies.get(pair.currency) ?? [];
    group.push(pair);
    currencies.set(pair.currency, group);
  }
  return Array.from(currencies, ([currency, rows]) => {
    const blocked: string[] = [];
    const seen = new Set<string>();
    let base: Peak | undefined;
    let alternative: Peak | undefined;
    for (const pair of rows) {
      const name = pair.definition.name;
      if (!name.trim() || seen.has(name) || !pair.methodologyVersion || pair.methodologyVersion !== rows[0].methodologyVersion
        || fundingChange(pair) === null) blocked.push(name);
      else {
        base = includeStress(base, String(pair.baseRequiredFunding), name);
        alternative = includeStress(alternative, String(pair.alternativeRequiredFunding), name);
      }
      seen.add(name);
    }
    for (const name of names) if (!seen.has(name)) blocked.push(name);
    const peaks = !blocked.length && base && alternative
      ? { base, alternative, change: subtractExactDecimals(alternative.amount, base.amount) } : null;
    return { currency, peaks, blocked };
  });
}
