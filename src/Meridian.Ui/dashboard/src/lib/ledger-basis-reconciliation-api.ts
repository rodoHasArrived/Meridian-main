import { getJson, type ApiRequestOptions } from "@/lib/api";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import { equalExactDecimals, subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";

/**
 * Client for GET /api/ledger/books/{id}/basis-reconciliation: two retained ledger books of one
 * reporting entity compared at one cutoff. The server attributes every difference to a shared
 * economic event or keeps it as an unexplained residual; this client only re-verifies the
 * arithmetic and the scope. It never computes a difference of its own.
 */
export type LedgerBasisReconciliationStatus = "Explained" | "UnexplainedResidual" | "Incompatible" | "Unavailable";
export type LedgerBasisDifferenceKind = "Measurement" | "Classification" | "RecognitionOrTiming" | "NotRecognized" | "AwaitingPosting" | "PeriodClose" | "Unattributed";
export type LedgerBasisBridgeSectionKind = "Assets" | "Liabilities" | "Equity" | "Revenue" | "Expenses" | "NetAssets";

export interface LedgerBasisPolicyAttribution { accountingPolicyId: string; accountingPolicyVersion: string; journalCount: number }
export interface LedgerBasisReconciliationBook {
  ledgerBookId: string; displayName: string; accountingBasis: string;
  accountingPolicyId: string; accountingPolicyVersion: string; baseCurrency: string;
  journalCount: number; postedPolicies: LedgerBasisPolicyAttribution[];
}
export interface LedgerBasisDifferenceAttribution {
  kind: LedgerBasisDifferenceKind; eventKeyKind: string | null; eventKey: string | null;
  primaryAmount: string; comparisonAmount: string; difference: string;
  primaryJournalEntryIds: string[]; comparisonJournalEntryIds: string[];
  /** Set for an event only one book carries. */
  eventType?: string; accountingDate?: string; unsettledReason?: string;
}
export interface LedgerBasisReconciliationLine {
  accountName: string; accountType: string; symbol: string | null; securityId: string | null; financialAccountId: string | null;
  postedInPrimary: boolean; postedInComparison: boolean;
  primaryBalance: string; comparisonBalance: string; difference: string; explained: string; unexplainedResidual: string;
  attributions: LedgerBasisDifferenceAttribution[];
}
export interface LedgerBasisBridgeSection {
  section: LedgerBasisBridgeSectionKind; accountCount: number;
  primaryTotal: string; measurement: string; classification: string; recognitionOrTiming: string;
  notRecognized: string; awaitingPosting: string; periodClose: string;
  unexplainedResidual: string; comparisonTotal: string; difference: string;
}
export interface LedgerEconomicEventBookPosting {
  ledgerBookId: string; accountingBasis: string; journalEntryId: string; sourceEventId: string | null;
  postingKind: string; accountingPolicyId: string; accountingPolicyVersion: string;
  reversalOfJournalEntryId?: string; reversedByJournalEntryId?: string;
}
export interface LedgerEconomicEventLineage {
  eventKeyKind: string; eventKey: string; postedInPrimary: boolean; postedInComparison: boolean;
  postings: LedgerEconomicEventBookPosting[];
}
export interface LedgerBasisReconciliation {
  status: LedgerBasisReconciliationStatus; reason: string | null; asOf: string; functionalCurrency: string | null;
  primary: LedgerBasisReconciliationBook; comparison: LedgerBasisReconciliationBook;
  lines: LedgerBasisReconciliationLine[]; bridge: LedgerBasisBridgeSection[]; economicEvents: LedgerEconomicEventLineage[];
  contentHash: string | null; methodology: string;
  accountsWithDifference: number; accountsWithUnexplainedResidual: number; eventsAwaitingPosting: number;
}
export interface LedgerBasisReconciliationQuery { bookId: string; comparisonBookId: string; asOf?: string | null }

const STATUSES: readonly LedgerBasisReconciliationStatus[] = ["Explained", "UnexplainedResidual", "Incompatible", "Unavailable"];
const KINDS: readonly LedgerBasisDifferenceKind[] = ["Measurement", "Classification", "RecognitionOrTiming", "NotRecognized", "AwaitingPosting", "PeriodClose", "Unattributed"];
const SECTIONS: readonly LedgerBasisBridgeSectionKind[] = ["Assets", "Liabilities", "Equity", "Revenue", "Expenses", "NetAssets"];

export async function getLedgerBasisReconciliation(query: LedgerBasisReconciliationQuery, options: ApiRequestOptions = {}): Promise<LedgerBasisReconciliation> {
  if (!query.bookId || !query.comparisonBookId || sameId(query.bookId, query.comparisonBookId)) {
    throw new Error("Choose a second ledger book of the same entity to reconcile against.");
  }
  const params = new URLSearchParams({ comparisonBookId: query.comparisonBookId });
  if (query.asOf) params.set("asOf", query.asOf);
  const result = await getJson<LedgerBasisReconciliation>(
    `/api/ledger/books/${encodeURIComponent(query.bookId)}/basis-reconciliation?${params.toString()}`,
    { ...options, allowDevelopmentFallback: false });
  return validateLedgerBasisReconciliation(result, query);
}

function sameId(left: string | null | undefined, right: string): boolean {
  return typeof left === "string" && left.toLowerCase() === right.toLowerCase();
}

/**
 * Refuses a response that names other books, a different cutoff, inexact amounts, or figures that
 * do not add up. A comparison the operator cannot verify is not shown with substitute numbers.
 */
export function validateLedgerBasisReconciliation(result: LedgerBasisReconciliation, query: LedgerBasisReconciliationQuery): LedgerBasisReconciliation {
  if (!result || !STATUSES.includes(result.status)
    || !sameId(result.primary?.ledgerBookId, query.bookId) || !sameId(result.comparison?.ledgerBookId, query.comparisonBookId)) {
    throw new Error("The reconciliation response does not match the selected ledger books.");
  }
  if (!Number.isFinite(Date.parse(result.asOf)) || (query.asOf && Date.parse(result.asOf) !== Date.parse(query.asOf))) {
    throw new Error("The reconciliation response does not match the selected cutoff.");
  }
  if (!Array.isArray(result.lines) || !Array.isArray(result.bridge)) {
    throw new Error("The reconciliation response is missing its account lines or bridge.");
  }
  if (result.status === "Incompatible" || result.status === "Unavailable") {
    if (result.lines.length > 0 || result.bridge.length > 0) {
      throw new Error("A reconciliation that compared no amounts must not carry figures.");
    }
    return result;
  }
  if (typeof result.contentHash !== "string" || !/^[a-f0-9]{64}$/.test(result.contentHash) || !result.functionalCurrency) {
    throw new Error("The reconciliation is missing its content hash or functional currency.");
  }
  const currency = result.functionalCurrency.trim().toUpperCase();
  if (!currency || [result.primary, result.comparison].some(book => book.baseCurrency?.trim().toUpperCase() !== currency)) {
    throw new Error("The reconciliation currency differs from the selected books.");
  }
  for (const line of result.lines) {
    const amounts = [line.primaryBalance, line.comparisonBalance, line.difference, line.explained, line.unexplainedResidual];
    if (!amounts.every(isTaxDecimalText) || !Array.isArray(line.attributions)
      || !equalExactDecimals(subtractExactDecimals(line.comparisonBalance, line.primaryBalance), line.difference)
      || !equalExactDecimals(sumExactDecimals([line.explained, line.unexplainedResidual]), line.difference)
      || line.attributions.some((attribution) => !KINDS.includes(attribution.kind)
        || ![attribution.primaryAmount, attribution.comparisonAmount, attribution.difference].every(isTaxDecimalText)
        || !equalExactDecimals(subtractExactDecimals(attribution.comparisonAmount, attribution.primaryAmount), attribution.difference))
      || !equalExactDecimals(sumExactDecimals(line.attributions.filter(a => a.kind !== "Unattributed").map(a => a.difference)), line.explained)
      || !equalExactDecimals(sumExactDecimals(line.attributions.filter(a => a.kind === "Unattributed").map(a => a.difference)), line.unexplainedResidual)) {
      throw new Error(`The reconciliation line for ${line.accountName} does not reconcile exactly.`);
    }
  }
  const residuals = result.lines.filter(line => !equalExactDecimals(line.unexplainedResidual, "0")).length;
  if (result.accountsWithDifference !== result.lines.filter(line => !equalExactDecimals(line.difference, "0")).length
    || result.accountsWithUnexplainedResidual !== residuals || (result.status === "Explained") !== (residuals === 0)) {
    throw new Error("The reconciliation status or counts disagree with the account lines.");
  }
  if (result.eventsAwaitingPosting !== basisEventsAwaitingPosting(result).length) {
    throw new Error("The count of events awaiting posting disagrees with the account lines.");
  }
  for (const section of result.bridge) {
    const steps = [section.primaryTotal, section.measurement, section.classification, section.recognitionOrTiming,
      section.notRecognized, section.awaitingPosting, section.periodClose, section.unexplainedResidual];
    if (!SECTIONS.includes(section.section) || ![...steps, section.comparisonTotal, section.difference].every(isTaxDecimalText)
      || !equalExactDecimals(sumExactDecimals(steps), section.comparisonTotal)
      || !equalExactDecimals(subtractExactDecimals(section.comparisonTotal, section.primaryTotal), section.difference)) {
      throw new Error(`The ${section.section} bridge does not reconcile exactly.`);
    }
  }
  checkBridgeCoverage(result);
  return result;
}

export interface BasisEventAwaitingPosting {
  key: string; eventType: string | null; accountingDate: string | null;
  /** The book whose own declaration requires the event but that does not carry it. */
  missingFrom: "primary" | "comparison"; journalEntryIds: string[];
}

/** One entry per economic event a book's own declaration requires but that book does not carry. */
export function basisEventsAwaitingPosting(result: LedgerBasisReconciliation): BasisEventAwaitingPosting[] {
  const events = new Map<string, BasisEventAwaitingPosting>();
  for (const attribution of result.lines.flatMap(line => line.attributions)) {
    if (attribution.kind !== "AwaitingPosting") continue;
    const key = `${attribution.eventKeyKind}:${attribution.eventKey}`;
    if (events.has(key)) continue;
    // The book that does not carry the event has no balance for it; the other book's journals are the evidence.
    const missingFrom = equalExactDecimals(attribution.primaryAmount, "0") ? "primary" : "comparison";
    events.set(key, { key, eventType: attribution.eventType ?? null, accountingDate: attribution.accountingDate ?? null, missingFrom,
      journalEntryIds: missingFrom === "primary" ? attribution.comparisonJournalEntryIds : attribution.primaryJournalEntryIds });
  }
  return [...events.values()];
}

// Verify the retained totals using exact decimal text. Never display a locally substituted total.
function checkBridgeCoverage({ lines, bridge }: LedgerBasisReconciliation) {
  const types: Record<LedgerBasisBridgeSectionKind, string[]> = {
    Assets: ["Asset"], Liabilities: ["Liability"], Revenue: ["Revenue"],
    Equity: ["Equity"], Expenses: ["Expense"], NetAssets: ["Asset", "Liability"]
  };
  let covered = 0;
  for (const section of SECTIONS) {
    const rows = lines.filter(line => types[section].includes(line.accountType));
    if (section !== "NetAssets") covered += rows.length;
    const entries = bridge.filter(entry => entry.section === section);
    if (!rows.length && !entries.length) continue;
    const entry = entries[0];
    const matches = (value: string, values: (line: LedgerBasisReconciliationLine) => string[]) => {
      const sum = (liability: boolean) => sumExactDecimals(rows
        .filter(row => (section === "NetAssets" && row.accountType === "Liability") === liability).flatMap(values));
      return equalExactDecimals(subtractExactDecimals(sum(false), sum(true)), value);
    };
    const byKind = (kind: LedgerBasisDifferenceKind) => (line: LedgerBasisReconciliationLine) =>
      line.attributions.filter(a => a.kind === kind).map(a => a.difference);
    if (!rows.length || entries.length !== 1 || entry.accountCount !== rows.length
      || !matches(entry.primaryTotal, line => [line.primaryBalance])
      || !matches(entry.comparisonTotal, line => [line.comparisonBalance])
      || !matches(entry.measurement, byKind("Measurement"))
      || !matches(entry.classification, byKind("Classification"))
      || !matches(entry.recognitionOrTiming, byKind("RecognitionOrTiming"))
      || !matches(entry.notRecognized, byKind("NotRecognized"))
      || !matches(entry.awaitingPosting, byKind("AwaitingPosting"))
      || !matches(entry.periodClose, byKind("PeriodClose"))
      || !matches(entry.unexplainedResidual, line => [line.unexplainedResidual])) {
      throw new Error(`The ${section} bridge does not match the account lines.`);
    }
  }
  if (covered !== lines.length) throw new Error("The bridge omits an account type.");
}
