import type { StrategyRunRecord, WorkstationFinancialValueDto } from "@/types";
import { exactDecimalText, parseExactDecimal, subtractExactDecimals } from "./exact-financial-value";
import { isFinancialValue } from "./financial-value";
import { formatFinancialValue } from "./financial-value-format";
import { formatRatioAsPercent, isUnavailableLabel, VALUE_STATE_LABELS } from "./format";
import { formatTaxDecimal, isTaxDecimalText } from "./ledger-tax-results-format";

const missing = VALUE_STATE_LABELS.unavailable;
type Evidence = WorkstationFinancialValueDto | null | undefined;
type RunPerformance = Pick<StrategyRunRecord, "netPnlValue" | "totalReturnValue" | "totalReturn" | "sharpe" | "sharpeMethodology">;

/** Compare validated invariant decimals, including values outside the browser's safe integer range. */
export function compareExactDecimals(a: string, b: string): number {
  const difference = subtractExactDecimals(a, b);
  if (difference == null) throw new Error("Comparison requires exact decimals");
  return difference.startsWith("-") ? -1 : /^0(?:\.0+)?$/.test(difference) ? 0 : 1;
}

function retained(value: Evidence, basis: string): string | null {
  if (!isFinancialValue(value) || value.basis !== basis || value.availability !== "Complete") return null;
  return parseExactDecimal(value.exactValue) ? value.exactValue ?? null : null;
}

export function runMoney(value: Evidence, basis: "NetPnl" | "NetPnlDelta" | "InitialEquity" | "FinalEquity" = "NetPnl") {
  const exact = retained(value, basis);
  return { exact, text: exact === null ? missing : formatFinancialValue(value, "money") };
}

export function runReturn(value: Evidence, legacy?: number | null, basis: "TotalReturn" | "TotalReturnDelta" = "TotalReturn") {
  // The original ratio was a distinct, typed field. Never infer a return from a P&L label.
  if (value === undefined && typeof legacy === "number" && Number.isFinite(legacy)) {
    return { exact: null, text: formatRatioAsPercent(legacy, { signed: true, minimumFractionDigits: 2, maximumFractionDigits: 2 }) };
  }
  const exact = value?.currency ? null : retained(value, basis);
  const ratio = parseExactDecimal(exact);
  if (!ratio) return { exact: null, text: missing };
  const percent = exactDecimalText({ coefficient: ratio.coefficient * 100n, scale: ratio.scale });
  const compact = percent.includes(".") ? percent.replace(/0+$/, "").replace(/\.$/, "") : percent;
  return { exact, text: `${ratio.coefficient > 0n ? "+" : ""}${formatTaxDecimal(compact, 2)}%` };
}

/** The comparison and curve responses retain a double. The card carries the invariant ratio as text. */
export function retainedSharpe(ratio: string | number | null | undefined, methodology?: string | null) {
  const method = typeof methodology === "string" ? methodology.trim() : "";
  const decimal = typeof ratio === "number" || isTaxDecimalText(ratio) ? parseExactDecimal(ratio) : null;
  if (!decimal || isUnavailableLabel(method)) {
    return { sharpe: missing, sharpeExact: null, sharpeMethodology: null };
  }
  const exact = exactDecimalText(decimal);
  return { sharpe: formatTaxDecimal(exact, 2), sharpeExact: exact, sharpeMethodology: method };
}

/** Old run cards mixed percentage and money in pnl and supplied a proxy in sharpe. */
export function strategyPerformance(run: RunPerformance) {
  const money = runMoney(run.netPnlValue);
  const totalReturn = runReturn(run.totalReturnValue, run.totalReturn);
  return {
    pnl: money.text,
    pnlExact: money.exact,
    totalReturn: totalReturn.text,
    ...retainedSharpe(run.sharpe, run.sharpeMethodology)
  };
}
