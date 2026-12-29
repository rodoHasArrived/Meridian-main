import { AmountPassportTrigger } from "@/components/meridian/amount-passport";
import { currencyMinorUnits, equalExactDecimals, parseExactDecimal } from "@/lib/exact-financial-value";
import { formatAmountWithCode, formatCurrencyAmount } from "@/lib/format";
import type { ReportLedgerAmountBinding } from "@/types/report-amount-proof";

/** A report reference carries the server decimal, including sub-minor-unit amounts and G29 exponents. */
export function exactReportValue(binding: ReportLedgerAmountBinding) {
  const reference = binding.amountPassport;
  if (reference?.unit !== "currency" || reference.origin !== "calculated" ||
    typeof reference.exactValue !== "string") return null;
  const parsed = parseExactDecimal(reference.exactValue);
  if (!parsed || parsed.scale > 28 || reference.isZero !== (parsed.coefficient === 0n)) return null;
  // Reject conflicting JSON fields. Only the legacy projection is compared at JS number precision.
  // The retained decimal string remains the sole input to the display and the passport.
  if (!equalExactDecimals(reference.exactValue, binding.amountText ?? binding.amount) || Number(reference.exactValue) !== binding.amount) return null;
  return formatCurrencyAmount(reference.exactValue, binding.currency, {
    showCode: true, decimals: Math.max(currencyMinorUnits(binding.currency), parsed.scale)
  });
}

export function RetainedAmountValue({ binding, context }: { binding: ReportLedgerAmountBinding; context?: string }) {
  const restricted = binding.proofAvailable !== true;
  const reference = restricted ? null : binding.amountPassport;
  const exact = reference && exactReportValue(binding);
  if (reference?.exactValue != null && !exact) return <span>Conflicting amount evidence</span>;
  // Keep the existing numeric display for legacy balances and reporting-only viewers.
  const displayValue = exact ?? formatAmountWithCode(binding.amount, binding.currency);
  const label = context ?? (binding.statementRow ? binding.label : `${binding.label} balance`);
  return <AmountPassportTrigger className="whitespace-nowrap font-mono" compact={!!context}
    ariaLabel={restricted ? `Amount passport restricted for ${label}` : `Inspect ${label} ${displayValue}`}
    selection={{
      label: context ?? (binding.statementRow ? binding.label : `${binding.label} report balance`),
      category: "Report amount", displayValue, currency: binding.currency, unit: "currency",
      origin: "calculated", zero: reference?.isZero ?? binding.amount === 0, reference, restricted
    }}>{displayValue}</AmountPassportTrigger>;
}
