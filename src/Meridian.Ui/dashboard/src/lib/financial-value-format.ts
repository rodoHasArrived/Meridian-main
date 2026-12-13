import { isFinancialValue } from "./financial-value";
import { formatTaxDecimal as formatExactDecimal } from "./ledger-tax-results-format";

/** Use currency metadata for padding only. Never pass the amount to Intl or round retained digits. */
function money(text: string, currency?: string | null): string {
  if (!currency) return `${formatExactDecimal(text)} · Currency unavailable`;
  const digits = new Intl.NumberFormat("en-US", { style: "currency", currency }).resolvedOptions().minimumFractionDigits;
  const value = formatExactDecimal(text, digits);
  if (currency !== "USD") return `${value} ${currency}`;
  return value.startsWith("-") ? `-$${value.slice(1)}` : `$${value}`;
}

/** The caller identifies the dimension. Absent currency on an amount never implies a quantity. */
export function formatFinancialValue(input: unknown, kind: "money" | "quantity"): string {
  if (input == null) return "Unavailable";
  if (!isFinancialValue(input)) return "Invalid financial evidence";
  if (input.exactValue == null) {
    return input.unavailableReason ? `Unavailable · ${input.unavailableReason}` : "Unavailable";
  }

  const parts = [kind === "money" ? money(input.exactValue, input.currency) : formatExactDecimal(input.exactValue)];
  if (input.coveredCount != null && input.totalCount != null && input.coveredCount < input.totalCount) {
    parts.push(`${input.coveredCount} of ${input.totalCount} covered`);
  }
  if (input.availability === "Stale") {
    parts.push(input.observedAtUtc ? `Stale · observed ${input.observedAtUtc}` : "Stale · observation time unavailable");
  }
  return parts.join(" · ");
}
