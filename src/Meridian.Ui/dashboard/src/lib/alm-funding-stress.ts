import type { AlmAlternativeResult, AlmFundingStress } from "@/types/asset-liability.types";
import { parseExactDecimal, subtractExactDecimals } from "./exact-financial-value";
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

function validClose(value: StressPair["baseClosing"]) {
  // Do not compare a legacy JSON number unless it is a safe integer.
  return typeof value === "number" ? Number.isSafeInteger(value) : parseExactDecimal(value) !== null;
}

/** Both legs use the same hypothetical stress, currency and horizon. */
export function compareFundingStress(pair: StressPair) {
  const { baseFirstShortfall: before, alternativeFirstShortfall: after, baseClosing, alternativeClosing } = pair;
  if (!pair.isComplete || !validClose(baseClosing) || !validClose(alternativeClosing)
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
