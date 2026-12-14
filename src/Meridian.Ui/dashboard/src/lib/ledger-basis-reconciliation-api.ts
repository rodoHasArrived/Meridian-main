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
export type LedgerBasisDifferenceKind = "Measurement" | "Classification" | "RecognitionOrTiming" | "Unattributed";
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
  unexplainedResidual: string; comparisonTotal: string; difference: string;
}
export interface LedgerEconomicEventBookPosting {
  ledgerBookId: string; accountingBasis: string; journalEntryId: string; sourceEventId: string | null;
  postingKind: string; accountingPolicyId: string; accountingPolicyVersion: string;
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
  accountsWithDifference: number; accountsWithUnexplainedResidual: number;
}
export interface LedgerBasisReconciliationQuery { bookId: string; comparisonBookId: string; asOf?: string | null }

const STATUSES: readonly LedgerBasisReconciliationStatus[] = ["Explained", "UnexplainedResidual", "Incompatible", "Unavailable"];
const KINDS: readonly LedgerBasisDifferenceKind[] = ["Measurement", "Classification", "RecognitionOrTiming", "Unattributed"];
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
  if (query.asOf && Date.parse(result.asOf) !== Date.parse(query.asOf)) {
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
  for (const line of result.lines) {
    const amounts = [line.primaryBalance, line.comparisonBalance, line.difference, line.explained, line.unexplainedResidual];
    if (!amounts.every(isTaxDecimalText) || !Array.isArray(line.attributions)
      || !equalExactDecimals(subtractExactDecimals(line.comparisonBalance, line.primaryBalance), line.difference)
      || !equalExactDecimals(sumExactDecimals([line.explained, line.unexplainedResidual]), line.difference)
      || line.attributions.some((attribution) => !KINDS.includes(attribution.kind)
        || ![attribution.primaryAmount, attribution.comparisonAmount, attribution.difference].every(isTaxDecimalText))) {
      throw new Error(`The reconciliation line for ${line.accountName} does not reconcile exactly.`);
    }
  }
  for (const section of result.bridge) {
    const steps = [section.primaryTotal, section.measurement, section.classification, section.recognitionOrTiming, section.unexplainedResidual];
    if (!SECTIONS.includes(section.section) || ![...steps, section.comparisonTotal, section.difference].every(isTaxDecimalText)
      || !equalExactDecimals(sumExactDecimals(steps), section.comparisonTotal)
      || !equalExactDecimals(subtractExactDecimals(section.comparisonTotal, section.primaryTotal), section.difference)) {
      throw new Error(`The ${section.section} bridge does not reconcile exactly.`);
    }
  }
  return result;
}
