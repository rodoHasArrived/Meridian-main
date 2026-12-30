import { parseExactDecimal } from "@/lib/exact-decimal";
import type { FacilityObservation, Pledge, TreasuryReviewData, TreasuryAccount, TreasuryHolding } from "@/types/treasury-review";
import { current } from "./treasury-review.shared";

// Quantities stay in holding units. Use the full decimal scale, never currency rounding.
const scale = 28;
function units(raw?: string | null) {
  if (typeof raw !== "string" || !/^\d{1,29}(?:\.\d{1,28})?$/.test(raw)) return null;
  const value = parseExactDecimal(raw);
  return value && value.units * 10n ** BigInt(scale - value.scale);
}

function quantity(value: bigint) {
  const digits = (value < 0n ? -value : value).toString().padStart(scale + 1, "0");
  const fraction = digits.slice(-scale).replace(/0+$/, "");
  return (value < 0n ? "-" : "") + digits.slice(0, -scale) + (fraction ? "." + fraction : "");
}

export function compareSale(data: TreasuryReviewData, account: TreasuryAccount, holding: TreasuryHolding,
  saleText: string, reserveText: string) {
  const read = Date.parse(holding.readAt);
  const snapshot = Date.parse(data.generatedAt);
  const held = units(holding.quantity);
  const pledged = units(holding.pledged);
  const free = units(holding.unpledged);
  if (holding.warning || account.holdingsNote || !Number.isFinite(read) || !Number.isFinite(snapshot) ||
      read > snapshot || held === null || pledged === null || free === null || held !== pledged + free ||
      !data.fundProfileId || !account.accountId || !holding.linkId || !holding.holdingId ||
      data.accounts.filter(a => a.accountId === account.accountId).length !== 1 ||
      account.holdings.filter(h => h.holdingId === holding.holdingId).length !== 1) {
    return { error: holding.warning || account.holdingsNote || "Refresh and reconcile the broker holding before comparing." };
  }

  const entries = current(data.register.pledges).filter(({ observation: p }) =>
    p.accountId === account.accountId && p.linkId === holding.linkId && p.holdingId === holding.holdingId);
  const seen = new Set<string>();
  const releases: { pledge: Pledge; lender: FacilityObservation; amount: bigint }[] = [];
  let total = 0n;
  for (const entry of entries) {
    const p = entry.observation;
    const amount = units(p.quantity);
    const facilities = data.liabilities.facilities.filter(f => f.facilityId === p.facilityId);
    const lender = facilities[0]?.current;
    const date = Date.parse(p.asOf);
    if (amount === null || entry.fundProfileId !== data.fundProfileId || p.symbol !== holding.symbol ||
        !p.facilityId || seen.has(p.facilityId) || !p.observationId || !p.reference?.trim() ||
        !Number.isFinite(date) || new Date(date).toISOString().slice(0, 10) !== p.asOf ||
        date > read || !(Date.parse(entry.recordedAt) <= snapshot) ||
        facilities.length !== 1 || lender?.fundProfileId !== data.fundProfileId ||
        lender.facilityId !== p.facilityId || data.liabilities.fundProfileId !== data.fundProfileId) {
      return { error: "Check pledge identity, dates and lender evidence before comparing." };
    }
    seen.add(p.facilityId);
    total += amount;
    if (amount > 0n) releases.push({ pledge: p, lender, amount });
  }
  if (total !== pledged) return { error: "Current pledges do not reconcile to the broker holding view." };

  const sale = units(saleText);
  const reserve = units(reserveText);
  if (sale === null || sale === 0n || sale > held) return { error: "Enter a positive sale up to the held quantity in plain decimal units." };
  if (reserve === null) return { error: "Enter a nonnegative reserve in plain decimal units." };

  const outcome = (released: bigint) => {
    const remaining = free + released - sale;
    const margin = remaining - reserve;
    return {
      pledged: quantity(pledged - released), remaining: quantity(remaining),
      gap: quantity(margin < 0n ? -margin : 0n), headroom: quantity(margin),
    };
  };
  const deficit = sale + reserve - free;
  return {
    after: quantity(held - sale), baseline: outcome(0n),
    minimum: deficit > pledged ? null : quantity(deficit > 0n ? deficit : 0n),
    multipleNeeded: deficit > 0n && deficit <= pledged && releases.every(r => r.amount < deficit),
    alternatives: releases.map(({ pledge, lender, amount }) => ({ pledge, lender, result: outcome(amount) })),
  };
}
