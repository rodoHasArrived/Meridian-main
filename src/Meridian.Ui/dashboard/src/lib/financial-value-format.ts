import { currencyMinorUnits } from "./exact-financial-value";
import { isFinancialValue } from "./financial-value";
import { formatTaxDecimal as formatExactDecimal } from "./ledger-tax-results-format";

/** Use currency metadata for padding only. Keep all retained digits, even beyond the currency minor unit. */
function money(text: string, currency?: string | null): string {
  if (!currency) return `${formatExactDecimal(text)} · Currency unavailable`;
  const digits = currencyMinorUnits(currency);
  const value = formatExactDecimal(text, digits);
  if (currency !== "USD") return `${value} ${currency}`;
  return value.startsWith("-") ? `-$${value.slice(1)}` : `$${value}`;
}

/** The caller identifies the dimension. Absent currency on an amount never implies a quantity. */
export function formatFinancialValue(
  input: unknown,
  kind: "money" | "quantity",
  { quantityUnit, signed = false, separateCaption = false }: { quantityUnit?: string; signed?: boolean; separateCaption?: boolean } = {}
): string {
  if (input == null) return "Unavailable";
  if (!isFinancialValue(input)) return "Invalid financial evidence";
  if (input.exactValue == null) {
    return input.unavailableReason ? `Unavailable · ${input.unavailableReason}` : "Unavailable";
  }

  const positive = !input.exactValue.startsWith("-") && /[1-9]/.test(input.exactValue);
  const value = kind === "money"
    ? money(input.exactValue, input.currency)
    : [formatExactDecimal(input.exactValue), quantityUnit].filter(Boolean).join(" ");
  const parts = [signed && positive ? `+${value}` : value];
  // Headline cards render coverage and observation in a separate accessible caption.
  if (separateCaption) return parts[0];
  if (input.coveredCount != null && input.totalCount != null && input.coveredCount < input.totalCount) {
    parts.push(`${input.coveredCount} of ${input.totalCount} covered`);
  }
  if (input.availability === "Stale") {
    parts.push(input.observedAtUtc ? `Stale · observed ${input.observedAtUtc}` : "Stale · observation time unavailable");
  }
  return parts.join(" · ");
}
