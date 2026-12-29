import { currencyMinorUnits, parseExactDecimal } from "@/lib/exact-financial-value";
import { isFinancialValue } from "@/lib/financial-value";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { formatCurrencyAmount, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  BrokerageHouseholdAccount, BrokerageHouseholdCurrencyTotal, BrokerageHouseholdPortfolio,
  WorkstationFinancialValueDto
} from "@/types";

function groupByCurrency(accounts: readonly BrokerageHouseholdAccount[]) {
  const groups = new Map<string, BrokerageHouseholdAccount[]>();
  for (const account of accounts) {
    if (account?.comparisonAsOf != null) continue;
    const currency = account?.currency?.trim().toUpperCase();
    if (!currency) continue;
    const group = groups.get(currency);
    if (group) group.push(account);
    else groups.set(currency, [account]);
  }
  return groups;
}

/**
 * A client-side scope change invalidates the server's household totals. One account's
 * balance is already the total for its currency unless its link is flagged. Filtering
 * away a second link cannot clear the broker's identity warning.
 */
export function buildHouseholdCurrencyTotals(
  accounts: readonly BrokerageHouseholdAccount[]
): BrokerageHouseholdCurrencyTotal[] {
  const groups = groupByCurrency(accounts);
  return [...groups.entries()]
    .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
    .map(([currency, members]) => {
      const account = members.length === 1 && !members[0].hasDuplicateLink ? members[0] : null;
      return {
        currency, accountCount: members.length,
        cash: account?.cash ?? null, equity: account?.equity ?? null,
        cashValue: account?.cashValue, equityValue: account?.equityValue
      };
    });
}

/** Only older responses lack an exact field. Never override a withheld value with legacy numbers. */
export function brokerageMoney(
  evidence: WorkstationFinancialValueDto | null | undefined,
  legacy: number | null,
  currency: string | null,
  { signed = false, decimals = 0, showCode = false } = {}
): string {
  if (evidence !== undefined) return formatFinancialValue(evidence, "money", { signed });

  // Retain the older payload's displayed denomination and all available fractional digits.
  if (legacy == null || !Number.isFinite(legacy) || Math.abs(legacy) > Number.MAX_SAFE_INTEGER) {
    return VALUE_STATE_LABELS.unavailable;
  }
  const scale = parseExactDecimal(legacy)?.scale ?? 0;
  const code = currency?.trim().toUpperCase() || null;
  const amount = formatCurrencyAmount(legacy, code, { signed, showCode, decimals: Math.max(decimals, scale) });
  return code ? amount : `${amount} · Currency unavailable`;
}

export function brokerageAccountAmounts(account: BrokerageHouseholdAccount) {
  return {
    equity: brokerageMoney(account.equityValue, account.equity, account.currency),
    cash: brokerageMoney(account.cashValue, account.cash, account.currency),
    buyingPower: brokerageMoney(account.buyingPowerValue, account.buyingPower, account.currency)
  };
}

function missingCurrencyLabel(portfolio: BrokerageHouseholdPortfolio): string {
  const count = portfolio.accounts.filter(account => account?.comparisonAsOf == null && !account?.currency?.trim()).length;
  return count ? `Currency unavailable for ${count} account${count === 1 ? "" : "s"}` : "";
}

export function householdTotalLabel(
  portfolio: BrokerageHouseholdPortfolio | null | undefined,
  key: "cash" | "equity"
): string {
  if (!portfolio) return VALUE_STATE_LABELS.unavailable;
  const missingCurrency = missingCurrencyLabel(portfolio);
  if (!portfolio.currencyTotals?.length) return missingCurrency || VALUE_STATE_LABELS.unavailable;
  const totals = portfolio.currencyTotals;
  const groups = groupByCurrency(portfolio.accounts);
  const codes = new Set(totals.map(total => total.currency?.trim().toUpperCase()));
  if (groups.size !== totals.length || codes.size !== totals.length) return VALUE_STATE_LABELS.unavailable;
  const labels = totals.map(total => {
    const code = total.currency?.trim().toUpperCase();
    const evidence = key === "cash" ? total.cashValue : total.equityValue;
    if (!code || groups.get(code)?.length !== total.accountCount
      || (evidence?.currency != null && evidence.currency !== code)
      || (evidence?.totalCount != null && evidence.totalCount !== total.accountCount)) {
      return VALUE_STATE_LABELS.unavailable;
    }

    if (groups.get(code)?.some(account => account.hasDuplicateLink)) {
      return `${code} withheld (possible duplicate link)`;
    }
    const label = brokerageMoney(evidence, total[key], code, { showCode: totals.length > 1 });
    if (isFinancialValue(evidence) && evidence.availability === "Unavailable"
      && evidence.coveredCount != null && evidence.totalCount != null) {
      return `${code} ${label} · ${evidence.coveredCount} of ${evidence.totalCount} accounts covered`;
    }
    const missing = evidence === undefined ? total[key] == null : !evidence?.exactValue;
    return missing ? `${code} ${label}` : label;
  });
  if (missingCurrency) labels.push(missingCurrency);
  return labels.join(" · ");
}

export function householdCurrencyLabel(portfolio: BrokerageHouseholdPortfolio): string {
  const codes = [...groupByCurrency(portfolio.accounts).keys()].sort();
  const missingCurrency = missingCurrencyLabel(portfolio);
  if (missingCurrency) codes.push(missingCurrency);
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
