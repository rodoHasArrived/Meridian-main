import { isApiError } from "@/lib/api-errors";
import { formatNumber, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type { InvestmentThesisCriterionRequest } from "@/types";

const MEASURE_LABELS: Record<string, string> = {
  "total-return": "Net return",
  "annualized-return": "Annualized return",
  "max-drawdown": "Largest drawdown",
  "sharpe-ratio": "Sharpe ratio",
  "fill-count": "Fills",
  "out-of-sample-sharpe": "Out-of-sample Sharpe ratio",
  "walk-forward-degradation": "Out-of-sample to in-sample ratio"
};

const FRACTION_MEASURES = new Set(["total-return", "annualized-return", "max-drawdown"]);

const CONCLUSION_LABELS: Record<string, string> = {
  "supported-so-far": "Supported so far",
  "not-supported": "Not supported",
  inconclusive: "Inconclusive",
  withdrawn: "Withdrawn"
};

export function thesisMeasureLabel(measure: string): string {
  return MEASURE_LABELS[measure] ?? measure;
}

export function thesisConclusionLabel(conclusion: string): string {
  return CONCLUSION_LABELS[conclusion] ?? conclusion;
}

/** A figure the result does not retain is named as unavailable. It is never shown as zero. */
export function formatThesisFigure(measure: string, value: number | null | undefined): string {
  if (typeof value !== "number" || !Number.isFinite(value)) return VALUE_STATE_LABELS.unavailable;
  if (FRACTION_MEASURES.has(measure)) return formatRatioAsPercent(value, { maximumFractionDigits: 2 });
  return formatNumber(value, { maximumFractionDigits: measure === "fill-count" ? 0 : 2 });
}

export function describeThesisCriterion(criterion: { measure: string; comparator: string; threshold: number }): string {
  const bound = criterion.comparator === "at-most" ? "at most" : "at least";
  return `${thesisMeasureLabel(criterion.measure)} ${bound} ${formatThesisFigure(criterion.measure, criterion.threshold)}`;
}

export interface ThesisCriteriaForm {
  minimumReturnPercent: string;
  maximumDrawdownPercent: string;
  minimumFills: string;
  deployedMaximumDrawdownPercent: string;
}

/**
 * Turns the form's percentages into the fractions the server reads. A blank field states no
 * criterion; text that is not a number is an error, never a silent zero.
 */
export function buildThesisCriteria(form: ThesisCriteriaForm): { criteria: InvestmentThesisCriterionRequest[]; errors: string[] } {
  const criteria: InvestmentThesisCriterionRequest[] = [];
  const errors: string[] = [];
  const read = (text: string, name: string): number | null => {
    const trimmed = text.trim();
    if (!trimmed) return null;
    // Plain decimals only: Number() would also accept "0x10" and "1e3".
    const value = /^-?\d+(\.\d+)?$/.test(trimmed) ? Number(trimmed) : Number.NaN;
    if (!Number.isFinite(value)) {
      errors.push(`${name} is not a number.`);
      return null;
    }
    return value;
  };

  const minimumReturn = read(form.minimumReturnPercent, "Minimum net return");
  if (minimumReturn !== null) criteria.push({ measure: "total-return", threshold: minimumReturn / 100, stage: "research" });
  const maximumDrawdown = read(form.maximumDrawdownPercent, "Maximum drawdown");
  if (maximumDrawdown !== null) criteria.push({ measure: "max-drawdown", threshold: maximumDrawdown / 100, stage: "research" });
  const minimumFills = read(form.minimumFills, "Minimum fills");
  if (minimumFills !== null) criteria.push({ measure: "fill-count", threshold: minimumFills, stage: "research" });
  const deployedDrawdown = read(form.deployedMaximumDrawdownPercent, "Maximum drawdown in paper or live");
  if (deployedDrawdown !== null) criteria.push({ measure: "max-drawdown", threshold: deployedDrawdown / 100, stage: "deployed" });
  return { criteria, errors };
}

/** The reasons the server gave for refusing a thesis command, or the fallback when it gave none. */
export function thesisErrorMessages(error: unknown, fallback: string): string[] {
  if (isApiError(error) && error.responseBody) {
    try {
      const body = JSON.parse(error.responseBody) as { errors?: unknown; error?: unknown };
      if (Array.isArray(body.errors)) {
        const messages = body.errors.filter((item): item is string => typeof item === "string" && item.trim().length > 0);
        if (messages.length > 0) return messages;
      }
      if (typeof body.error === "string" && body.error.trim()) return [body.error];
    } catch {
      // Not JSON: fall through to the status-based message.
    }
  }
  if (isApiError(error) && error.status === 403) return ["Recording a thesis needs permission to manage strategies."];
  return [fallback];
}
