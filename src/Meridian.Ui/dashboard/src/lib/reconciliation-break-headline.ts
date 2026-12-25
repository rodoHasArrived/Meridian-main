/**
 * What a reconciliation break is, in one line: a title that tells it apart from its neighbours and
 * the difference in money when the source declared one. Follows the same rules as the server's
 * Meridian.Contracts.Workstation.ReconciliationBreakHeadline.
 */
import { parseExactDecimal } from "@/lib/exact-financial-value";
import type { ReconciliationBreakQueueItem } from "@/types";

/** A signed amount in one declared currency, as exact decimal text. */
export interface KnownAmount {
  value: string;
  currency: string;
}

/** Said wherever an amount is missing. A missing amount is never shown or ranked as zero. */
export const AMOUNT_NOT_KNOWN = "Amount not known";

const MAX_REASON_LENGTH = 120;

const KIND_LABELS: Record<string, string> = {
  cashmismatch: "Cash difference",
  amountmismatch: "Amount difference",
  timingmismatch: "Timing difference",
  missingledgercoverage: "Missing from the ledger",
  missingportfoliocoverage: "Missing from the portfolio",
  missingbankcoverage: "Missing from the bank",
  missingcashcoverage: "Missing cash record",
  missingexternalstatementcoverage: "Missing from the statement",
  externalstatementmismatch: "Statement difference",
  classificationgap: "Not classified",
  partialmatch: "Partial match"
};

/** Categories outside the server's list, from older records, are read by the word they contain. */
function kindFromWords(category: string): string {
  if (/cash|fee/.test(category)) return "Cash difference";
  if (/amount/.test(category)) return "Amount difference";
  if (/quantity|position/.test(category)) return "Position difference";
  return /timing/.test(category) ? "Timing difference" : "Reconciliation difference";
}

/** Kind of break, then the recorded reason, e.g. "Cash difference: custodian balance is higher". */
export function reconciliationBreakTitle(item: Pick<ReconciliationBreakQueueItem, "category" | "reason" | "breakId">): string {
  const category = (item.category ?? "").replace(/[\s_-]/g, "").toLowerCase();
  const kind = KIND_LABELS[category] ?? kindFromWords(category);
  let reason = (item.reason ?? "").split(/\s+/).filter(Boolean).join(" ");
  // Without a reason the case id is the only thing that separates two breaks of one kind.
  if (!reason) return `${kind}: case ${item.breakId}`;
  if (reason.length > MAX_REASON_LENGTH) {
    const end = reason.lastIndexOf(" ", MAX_REASON_LENGTH);
    reason = `${reason.slice(0, end > MAX_REASON_LENGTH / 2 ? end : MAX_REASON_LENGTH).trimEnd()}…`;
  }
  return `${kind}: ${reason.replace(/\.+$/, "")}`;
}

/**
 * The difference in value, or null when it is not known. It is known only when the source gave one
 * complete money comparison in a declared currency; a bare number with no currency is not used.
 */
export function knownBreakDifference(item: Pick<ReconciliationBreakQueueItem, "measures" | "statementEvidence">): KnownAmount | null {
  if (item.statementEvidence) {
    // Positions, and trades with a quantity, also carry a units residual, so the money row is the
    // one the evidence names.
    const { residuals, amountMeasure } = item.statementEvidence.match;
    const amounts = residuals.filter((row) => row.measure === amountMeasure);
    return amounts.length === 1 ? knownAmount(amounts[0].residual, amounts[0].unit) : null;
  }
  const values = (item.measures ?? []).filter((measure) => measure.kind === "Value");
  const [measure] = values;
  if (values.length !== 1 || measure.unavailableReason?.trim()
    || (measure.expectedExact ?? measure.expected) == null || (measure.actualExact ?? measure.actual) == null) return null;
  return knownAmount(measure.varianceExact ?? measure.variance, measure.unit);
}

export function knownAmount(value: string | number | null | undefined, unit: string | null | undefined): KnownAmount | null {
  const currency = unit?.trim().toUpperCase() ?? "";
  // A JSON number past this size has already lost digits, so it is not an amount to state or rank by.
  if (typeof value === "number" && Math.abs(value) > Number.MAX_SAFE_INTEGER) return null;
  return /^[A-Z]{3}$/.test(currency) && parseExactDecimal(value) ? { value: String(value).trim(), currency } : null;
}

/** Orders two amounts of one currency by size, largest first, ignoring sign. */
export function compareAmountSize(left: KnownAmount, right: KnownAmount): number {
  if (left.currency !== right.currency) throw new Error("Amounts in different currencies cannot be compared.");
  const a = parseExactDecimal(left.value)!;
  const b = parseExactDecimal(right.value)!;
  const scale = Math.max(a.scale, b.scale);
  const size = (amount: typeof a) => (amount.coefficient < 0n ? -amount.coefficient : amount.coefficient) * 10n ** BigInt(scale - amount.scale);
  const difference = size(b) - size(a);
  return difference > 0n ? 1 : difference < 0n ? -1 : 0;
}
