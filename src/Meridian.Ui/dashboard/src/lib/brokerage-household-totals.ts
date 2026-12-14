// Brokerage household totals: cash and equity grouped by currency, never summed across
// currencies, with an unreported balance kept as null rather than counted as zero. Buying power
// is per account only.
import { currencyMinorUnits, parseExactDecimal } from "@/lib/exact-financial-value";
import { formatCurrencyAmount, formatCurrencyAmountsByCurrency, VALUE_STATE_LABELS } from "@/lib/format";
import type { BrokerageHouseholdCurrencyTotal, BrokerageHouseholdPortfolio } from "@/types";

/**
 * Household cash and equity per currency, matching the server's grouping: an account with no
 * reported currency is left out, and a total is null when any account in its currency did not
 * report that balance.
 */
export function buildHouseholdCurrencyTotals(
  accounts: readonly BrokerageHouseholdPortfolio["accounts"][number][]
): BrokerageHouseholdCurrencyTotal[] {
  const groups = new Map<string, BrokerageHouseholdPortfolio["accounts"][number][]>();
  for (const account of accounts) {
    const currency = account?.currency?.trim().toUpperCase();
    if (!currency) continue;
    groups.set(currency, [...(groups.get(currency) ?? []), account]);
  }

  const sumKnown = (values: (number | null | undefined)[]): number | null =>
    values.every((value) => typeof value === "number" && Number.isFinite(value))
      ? values.reduce<number>((total, value) => total + (value as number), 0)
      : null;

  return [...groups.entries()]
    .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
    .map(([currency, members]) => ({
      currency,
      cash: sumKnown(members.map((account) => account.cash)),
      equity: sumKnown(members.map((account) => account.equity)),
      accountCount: members.length
    }));
}

/**
 * Household cash or equity, one amount per currency. Never sums across currencies; a currency
 * whose total is unknown says so instead of showing zero.
 */
export function householdTotalLabel(
  portfolio: BrokerageHouseholdPortfolio | null | undefined,
  key: "cash" | "equity"
): string {
  return currencyTotalsLabel(portfolio?.currencyTotals, key);
}

export function currencyTotalsLabel(
  totals: readonly BrokerageHouseholdCurrencyTotal[] | null | undefined,
  key: "cash" | "equity"
): string {
  return formatCurrencyAmountsByCurrency(
    totals?.map((total) => ({ currency: total.currency, amount: total[key] })),
    { context: "summary" });
}

export function householdCurrencyLabel(portfolio: BrokerageHouseholdPortfolio): string {
  const codes = (portfolio.currencyTotals ?? []).map((total) => total.currency);
  return codes.length > 0 ? codes.join(", ") : VALUE_STATE_LABELS.unavailable;
}

/** Detail views keep each broker's precision, including nonzero sub-cent observations. */
export function brokerageAmount(value: string | number | null | undefined, currency: string | null): string {
  const parsed = parseExactDecimal(value);
  if (!parsed || !currency?.trim()) return VALUE_STATE_LABELS.unavailable;
  return formatCurrencyAmount(value, currency, {
    showCode: true,
    decimals: Math.max(currencyMinorUnits(currency), parsed.scale)
  });
}
